using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices.Guider;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// A run and a guider that may be gone: PHD2 is another program, on another computer perhaps, which a person can close, and which can hang. No command to it is
/// the end of the night (<c>docs/architecture/driver-resilience.md</c>).
/// </summary>
internal partial record Session
{
    /// <summary>
    /// The guider was last told to stop, or to go on after a pause, and did not say that it had: what it says of itself is from before the mount moved.
    /// <see cref="StartGuidingAsync"/> stops it first, or it would take "guiding" for a start that is done, on the other side of the pier.
    /// </summary>
    private volatile bool _guiderOwesAStop;

    /// <summary>
    /// Keeps what the guider says went wrong since it was last started: the imaging loop logs it before it starts it again, and a run that cannot start without
    /// its guider names it.
    /// </summary>
    private void OnGuidingError(object? sender, GuidingErrorEventArgs e) => _guidingErrors.Enqueue(e);

    /// <summary>
    /// Stops the guiding, for something that has to be done whether the guider answers or not (a refocus, a meridian flip): one that does not is logged and
    /// stopped before it guides again.
    /// </summary>
    private async ValueTask StopGuidingAsync(CancellationToken cancellationToken)
        => _guiderOwesAStop = !await TryGuiderAsync("stop", ct => Setup.Guider.Driver.StopCaptureAsync(TimeSpan.FromSeconds(15), ct), cancellationToken);

    /// <summary>
    /// Starts the guiding, connecting a guider that is not connected first. False when it did not start, whatever the reason: a run goes on from there.
    /// </summary>
    private async ValueTask<bool> StartGuidingAsync(CancellationToken cancellationToken)
    {
        var guider = Setup.Guider.Driver;
        _guidingErrors.Clear();
        var guides = await ResilientInvokeAsync(
            guider,
            async ValueTask<bool> (CancellationToken ct) =>
            {
                if (_guiderOwesAStop)
                {
                    await StopGuidingAsync(ct);
                }
                return !_guiderOwesAStop && await CatchAsync(OpenWhatItGuidesWithAsync, ct)
                    && await guider.StartGuidingLoopAsync(Configuration.GuidingTries, MountMayTrackOnAsync, ct);
            },
            ResilientCallOptions.NonIdempotentAction, cancellationToken);
        if (guides)
        {
            _guidingErrors.Clear(); // of the tries before the one that worked, and no reason why it stops later
        }
        return guides;

        // The guider built in here looks through a camera of the rig and moves its mount, and opens neither again: that is the run's to do. PHD2 has connections of
        // its own.
        async ValueTask OpenWhatItGuidesWithAsync(CancellationToken ct)
        {
            await OpenAgainAsync(Setup.Mount.Driver, ct);
            if (Setup.GuiderSetup.Camera?.Driver is { } guideCamera)
            {
                await OpenAgainAsync(guideCamera, ct);
            }
        }

        // A start can take many minutes, and the poll is what keeps the mount's limits. One that stands still at its limit has nothing to guide.
        async ValueTask<bool> MountMayTrackOnAsync(CancellationToken ct)
        {
            await PollDeviceStatesAsync(ct);
            return MountEndsTheRun is null;
        }
    }

    /// <summary>Has the guider do <paramref name="command"/>; false, and logged, when it did not. Only the run's own cancel is thrown.</summary>
    private async ValueTask<bool> TryGuiderAsync(string what, Func<CancellationToken, ValueTask> command, CancellationToken cancellationToken)
    {
        try
        {
            await command(cancellationToken);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Guider {Guider} did not {What}: {Message}", Setup.Guider, what, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Null once the guiding has stopped, which it has to before the mount slews; else, logged, what to tell the person. A guider that is gone is connected again as
    /// soon as it is back, and waited for as long as a silent mount is (<see cref="MaxDeviceSilence"/>): without it the run guides nothing.
    /// The wait counts from the first ask that failed, not from before it: more than that long can pass during one ask (a computer that slept in the middle of
    /// it), and a guider that was never waited for would be given up (#2958).
    /// </summary>
    internal async ValueTask<string?> EnsureGuidingStoppedAsync(CancellationToken cancellationToken)
    {
        var guider = Setup.Guider.Driver;
        long? failedSince = null;
        var saidThatItWaits = false;
        while (true)
        {
            Exception failure;
            try
            {
                if (!guider.Connected)
                {
                    // Not through ResilientInvokeAsync, which counts a fault for every connect: a minute of these ended the night.
                    await guider.ConnectAsync(cancellationToken);
                }
                await guider.StopCaptureAsync(TimeSpan.FromSeconds(15), cancellationToken);
                _guiderOwesAStop = false;
                if (saidThatItWaits)
                {
                    _currentActivity = null;
                }
                return null;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                failure = ex;
            }

            // One reading for both, so the first failure has waited exactly nothing.
            var now = _timeProvider.GetTimestamp();
            failedSince ??= now;
            var waited = _timeProvider.GetElapsedTime(failedSince.Value, now);
            if (waited >= MaxDeviceSilence)
            {
                _logger.LogError(failure, "Guider {Guider} has not stopped for {Waited}, and has been asked long enough.", Setup.Guider, waited);
                return guider.Connected
                    ? $"The guider did not stop, so the mount could not be moved: {failure.Message}"
                    : $"The guider is gone and did not come back: {failure.Message}";
            }

            _logger.LogWarning(failure, "Guider {Guider} did not stop, asking again: {Message}", Setup.Guider, failure.Message);
            // As in EnsureMountTracksAsync: the poll keeps the mount's limits.
            _currentActivity = "Waiting for the guider to answer\u2026";
            saidThatItWaits = true;
            await _timeProvider.SleepAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await PollDeviceStatesAsync(cancellationToken);
        }
    }
}

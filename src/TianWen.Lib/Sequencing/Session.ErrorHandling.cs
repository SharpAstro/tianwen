using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Usb;
using TianWen.Lib.Extensions;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Sequencing;

internal partial record Session
{
    internal bool Catch(Action action) => _logger.Catch(action);

    internal T Catch<T>(Func<T> func, T @default = default) where T : struct => _logger.Catch(func, @default);
    internal ValueTask<bool> CatchAsync(Func<CancellationToken, ValueTask> asyncFunc, CancellationToken cancellationToken)
        => _logger.CatchAsync(asyncFunc, cancellationToken);
    internal Task<bool> CatchAsync(Func<CancellationToken, Task> asyncFunc, CancellationToken cancellationToken)
        => _logger.CatchAsync(asyncFunc, cancellationToken);


    internal ValueTask<T> CatchAsync<T>(Func<CancellationToken, ValueTask<T>> asyncFunc, CancellationToken cancellationToken, T @default = default) where T : struct
        => _logger.CatchAsync(asyncFunc, cancellationToken, @default);

    /// <summary>
    /// Session-scoped <see cref="ResilientCall.InvokeAsync"/> that has a device opened
    /// again whose connection is gone (<see cref="OpenAgainAsync"/>). Hot-path callers
    /// should use this overload rather than <see cref="ResilientCall"/> directly
    /// so every loss is counted against escalation.
    /// </summary>
    internal ValueTask<T> ResilientInvokeAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask<T>> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken)
        => ResilientCall.InvokeAsync(driver, op, options, cancellationToken, OpenAgainAsync);

    /// <summary>Void <see cref="ValueTask"/> variant. See <see cref="ResilientInvokeAsync{T}"/>.</summary>
    internal ValueTask ResilientInvokeAsync(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken)
        => ResilientCall.InvokeAsync(driver, op, options, cancellationToken, OpenAgainAsync);

    /// <summary><see cref="Task{T}"/> variant for drivers that expose Task-returning methods.</summary>
    internal ValueTask<T> ResilientInvokeAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, Task<T>> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken)
        => ResilientCall.InvokeAsync(driver, op, options, cancellationToken, OpenAgainAsync);

    /// <summary>Void <see cref="Task"/> variant.</summary>
    internal ValueTask ResilientInvokeAsync(
        IDeviceDriver driver,
        Func<CancellationToken, Task> op,
        ResilientCallOptions options,
        CancellationToken cancellationToken)
        => ResilientCall.InvokeAsync(driver, op, options, cancellationToken, OpenAgainAsync);

    /// <summary>
    /// Increments the per-driver fault counter: once for a connection that is lost (<see cref="OpenAgainAsync"/>),
    /// and once where a connected device does not answer several polls in a row, so that both are visible to the
    /// session's escalation policy.
    /// </summary>
    internal void OnDriverReconnect(IDeviceDriver driver)
    {
        var count = _driverFaultCounts.AddOrUpdate(driver, 1, static (_, current) => current + 1);
        _logger.LogWarning("Driver {Device} fault count now {Count}/{Threshold}.{Usb}",
            driver.Name, count, Configuration.DeviceFaultEscalationThreshold, UsbTroubleBeside(driver));
    }

    /// <summary>How long ago USB can have lost a device for that to be the cause of a fault it has now: a poll or two, a retry, a reconnect.</summary>
    private static readonly TimeSpan RecentUsbTrouble = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What USB did to <paramref name="driver"/>'s device since <paramref name="since"/> (#1745), or null: nothing, or nothing says which USB
    /// device it is, or nobody watches USB here.
    /// </summary>
    private UsbTrouble? UsbTroubleOf(IDeviceDriver driver, DateTimeOffset since)
    {
        if (_usbHistory is not { } usb)
        {
            return null;
        }
        foreach (var (device, itsDriver) in Setup.Devices())
        {
            if (ReferenceEquals(itsDriver, driver))
            {
                return usb.TroubleOf(device, since);
            }
        }
        return null;
    }

    /// <summary>
    /// The same as the end of a log line about the device's fault, a space before it, or nothing. Since <paramref name="since"/>, when an
    /// exposure that was lost began, or else within <see cref="RecentUsbTrouble"/>.
    /// </summary>
    private string UsbTroubleBeside(IDeviceDriver driver, DateTimeOffset? since = null)
        => UsbTroubleOf(driver, since ?? _timeProvider.GetUtcNow() - RecentUsbTrouble) is { } trouble ? $" {trouble.Said}" : "";

    /// <summary>
    /// Why the run ends on <paramref name="device"/>, in words for a person: <paramref name="says"/>, what USB did to it since the run began if
    /// it did, and what to check, which is <paramref name="check"/> where USB has nothing to say.
    /// </summary>
    private string EndedBy(IDeviceDriver device, string says, string check)
        => UsbTroubleOf(device, _phaseTimeline.TryPeek(out var began) ? began.StartTime : DateTimeOffset.MinValue) is { } trouble
            ? $"{device.Name} {says}. {trouble.Said} Check {trouble.WhatToCheck}, then start again."
            : $"{device.Name} {says}. Check {check}, then start again.";

    /// <summary>What a person is told of a device that has used up its reconnects (<see cref="TryFindEscalatedDriver"/>).</summary>
    private string KeepsLosingItsConnection(IDeviceDriver device) => EndedBy(device, "keeps losing its connection", "its power and its cable");

    /// <summary>What a person is told of a device the run has given up waiting for.</summary>
    private string DoesNotAnswer(IDeviceDriver device) => EndedBy(device, "does not answer any more", "its power and its connection");

    /// <summary>
    /// Current fault count for <paramref name="driver"/>. Returns <c>0</c> if the driver
    /// has never had a reconnect. Exposed internally for tests.
    /// </summary>
    internal int GetFaultCount(IDeviceDriver driver)
        => _driverFaultCounts.TryGetValue(driver, out var count) ? count : 0;

    /// <summary>
    /// Called once per successful frame write. Every
    /// <see cref="SessionConfiguration.DeviceFaultDecayFrames"/> frames, decays every
    /// non-zero counter by one. A bad hour shouldn't block the rest of the session, but
    /// we only forgive when the devices are actually working.
    /// </summary>
    internal void DecayFaultCountersOnFrameSuccess()
    {
        var decayEvery = Configuration.DeviceFaultDecayFrames;
        if (decayEvery <= 0)
        {
            return;
        }

        var frames = Interlocked.Increment(ref _framesSinceLastFaultDecay);
        if (frames < decayEvery)
        {
            return;
        }

        // Reset window; best-effort: a race that under-counts one frame just delays
        // the decay by one tick, which is fine.
        Interlocked.Exchange(ref _framesSinceLastFaultDecay, 0);

        foreach (var (driver, count) in _driverFaultCounts)
        {
            if (count > 0)
            {
                _driverFaultCounts.AddOrUpdate(driver, 0, static (_, c) => Math.Max(0, c - 1));
            }
        }
    }

    /// <summary>
    /// Returns the first driver whose fault counter has reached
    /// <see cref="SessionConfiguration.DeviceFaultEscalationThreshold"/>, or <c>null</c>
    /// if no driver has escalated. Callers that get a non-null result should return
    /// <see cref="ImageLoopNextAction.DeviceUnrecoverable"/> and let the outer loop
    /// finalise the session.
    /// </summary>
    internal IDeviceDriver? TryFindEscalatedDriver()
    {
        var threshold = Configuration.DeviceFaultEscalationThreshold;
        foreach (var (driver, count) in _driverFaultCounts)
        {
            if (count >= threshold)
            {
                return driver;
            }
        }
        return null;
    }

    // The cameras whose last picture failed and has been said to (TryGetImageAsync), until they give one.
    private readonly ConcurrentDictionary<ICameraDriver, bool> _saidWithoutPicture = new();

    // For how many polls, and since when, a device has given no sign of life (PollSignOfLifeAsync). Absent while it gives one.
    private readonly ConcurrentDictionary<IDeviceDriver, (int Polls, long Since)> _silent = new();

    /// <summary>
    /// How long the mount or a camera may give no sign of life (<see cref="PollSignOfLifeAsync{T}"/>) before the run gives it up. An ASCOM or an Alpaca device
    /// that is gone still says it is connected: it counts one fault and no more, which never adds up to the escalation (<see cref="TryFindEscalatedDriver"/>).
    /// </summary>
    internal static readonly TimeSpan MaxDeviceSilence = TimeSpan.FromMinutes(5);

    /// <summary>The failed polls in a row below which a device is late with an answer and not silent, however long ago the first of them was.</summary>
    private const int MIN_POLLS_OF_SILENCE = 10;

    /// <summary>How long <paramref name="driver"/> has given no sign of life; zero while it gives one.</summary>
    internal TimeSpan SilentFor(IDeviceDriver driver)
        => _silent.TryGetValue(driver, out var silence) && silence.Polls >= MIN_POLLS_OF_SILENCE
            ? _timeProvider.GetElapsedTime(silence.Since)
            : TimeSpan.Zero;

    /// <summary>The mount, or else the first camera, that has been silent for <see cref="MaxDeviceSilence"/>, or <c>null</c>: without it no light is taken.</summary>
    internal IDeviceDriver? TryFindSilentDriver()
    {
        if (SilentFor(Setup.Mount.Driver) >= MaxDeviceSilence)
        {
            return Setup.Mount.Driver;
        }
        foreach (var telescope in Setup.Telescopes)
        {
            if (SilentFor(telescope.Camera.Driver) >= MaxDeviceSilence)
            {
                return telescope.Camera.Driver;
            }
        }
        return null;
    }

    /// <summary>
    /// Telemetry-poll read that tolerates transient faults, AND opens the device again
    /// whose connection is gone (<see cref="OpenAgainAsync"/>). Returns
    /// <paramref name="fallback"/> on failure (the poll is always best-effort).
    /// <para>
    /// Why here too: plain <c>CatchAsync</c> swallows failures forever, so a dropped
    /// USB cable silently freezes the telemetry strip until the next exposure. This way
    /// the device is there again by the time the imaging loop issues the next exposure.
    /// One that is connected and does not answer <see cref="PROACTIVE_RECONNECT_THRESHOLD"/>
    /// polls in a row is told to connect as well: some drivers look at their connection then
    /// (Gemini's), and the others do nothing.
    /// </para>
    /// </summary>
    internal async ValueTask<T> PollDriverReadAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask<T>> op,
        T fallback,
        CancellationToken cancellationToken) where T : struct
        => await PollDriverReadOrNullAsync(driver, op, cancellationToken) ?? fallback;

    /// <summary><see cref="PollDriverReadAsync{T}"/> for a caller that has to know that the device gave no answer: <c>null</c> then.</summary>
    internal async ValueTask<T?> PollDriverReadOrNullAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask<T>> op,
        CancellationToken cancellationToken) where T : struct
    {
        try
        {
            // Not one that is not connected: its driver answers that nothing moves and nothing is parked, which is no failure of the poll.
            if (driver.Connected)
            {
                await OpenAgainAsync(driver, cancellationToken);
            }

            var result = await op(cancellationToken);
            // Of a device that gives no sign of life this is the driver's own answer, and no end of the failures: every round of polls would begin them
            // anew, and count another fault, so that a mount silent for half a minute ended the night.
            if (!_silent.ContainsKey(driver))
            {
                _consecutivePollFailures.TryRemove(driver, out _);
            }
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await OnPollFailedAsync(driver, ex, cancellationToken);
            return null;
        }
    }

    /// <summary>
    /// <see cref="PollDriverReadOrNullAsync{T}"/> of the one status that shows whether a device is there at all, since no driver has it without asking: whether
    /// the mount tracks, what a camera does, where a cover stands. Other reads go on being answered when the device is gone, by a driver that found the member
    /// missing or has no model of the axis, so they prove nothing (<see cref="SilentFor"/>).
    /// </summary>
    internal async ValueTask<T?> PollSignOfLifeAsync<T>(
        IDeviceDriver driver,
        Func<CancellationToken, ValueTask<T>> op,
        CancellationToken cancellationToken) where T : struct
    {
        var answer = await PollDriverReadOrNullAsync(driver, op, cancellationToken);
        NoteSignOfLife(driver, answer is not null);
        return answer;
    }

    private void NoteSignOfLife(IDeviceDriver driver, bool given)
    {
        if (given)
        {
            _silent.TryRemove(driver, out _);
            _consecutivePollFailures.TryRemove(driver, out _);
        }
        else
        {
            _silent.AddOrUpdate(driver, static (_, now) => (1, now), static (_, silence, _) => (silence.Polls + 1, silence.Since), _timeProvider.GetTimestamp());
        }
    }

    private async ValueTask OnPollFailedAsync(IDeviceDriver driver, Exception ex, CancellationToken cancellationToken)
    {
        var failures = _consecutivePollFailures.AddOrUpdate(driver, 1, static (_, c) => c + 1);
        _logger.LogDebug(ex, "Telemetry poll for {Device} failed (consecutive: {Count}): {Message}",
            driver.Name, failures, ex.Message);

        // Only fire on the exact threshold crossing, not every subsequent failure.
        // The counter stays above threshold until one poll succeeds, so a failed
        // reconnect won't cause a storm of retries on every poll tick. A device whose
        // connection is gone is opened by the polls themselves (OpenAgainAsync).
        if (failures == PROACTIVE_RECONNECT_THRESHOLD && !driver.ConnectionLost && !_gone.ContainsKey(driver))
        {
            _logger.LogWarning(
                "Telemetry poll for {Device} failed {Count} consecutive times; triggering proactive reconnect.",
                driver.Name, failures);
            OnDriverReconnect(driver);
            try
            {
                await driver.ConnectAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception reconnectEx)
            {
                _logger.LogWarning(reconnectEx,
                    "Proactive reconnect for {Device} threw {Type}: {Message}.",
                    driver.Name, reconnectEx.GetType().Name, reconnectEx.Message);
            }
        }
    }

    /// <summary>
    /// The picture of <paramref name="camera"/>, or <c>null</c> when it has none yet or did not answer, which is logged and is no sign of life
    /// (<see cref="SilentFor"/>). For the loops that wait for a picture: they ask again, and one that never comes is a missing frame, not the end of the run.
    /// It is said once until the camera gives a picture again, then only in detail: the loops ask every 100 ms.
    /// </summary>
    internal async ValueTask<Image?> TryGetImageAsync(ICameraDriver camera, CancellationToken cancellationToken)
    {
        try
        {
            var image = await ResilientInvokeAsync(camera, camera.GetImageAsync, ResilientCallOptions.PolledRead, cancellationToken);
            NoteSignOfLife(camera, given: true);
            if (image is not null)
            {
                _saidWithoutPicture.TryRemove(camera, out _);
            }
            return image;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Log(_saidWithoutPicture.TryAdd(camera, true) ? LogLevel.Warning : LogLevel.Debug, ex,
                "Camera {CameraName} did not give its picture.{Usb} {Message}", camera.Name, UsbTroubleBeside(camera), ex.Message);
            await OnPollFailedAsync(camera, ex, cancellationToken);
            NoteSignOfLife(camera, given: false);
            return null;
        }
    }

    /// <summary>
    /// Capability-gated variant of <see cref="PollDriverReadAsync{T}"/>. When
    /// <paramref name="capable"/> is <see langword="false"/> (driver reports it
    /// doesn't support this read), returns <paramref name="fallback"/> without
    /// calling <paramref name="op"/> and without touching failure counters.
    /// </summary>
    internal ValueTask<T> PollDriverReadAsyncIf<T>(
        IDeviceDriver driver,
        bool capable,
        Func<CancellationToken, ValueTask<T>> op,
        T fallback,
        CancellationToken cancellationToken) where T : struct
        => capable
            ? PollDriverReadAsync(driver, op, fallback, cancellationToken)
            : ValueTask.FromResult(fallback);

    /// <summary>Current consecutive-poll-failure count for diagnostics / tests.</summary>
    internal int GetConsecutivePollFailures(IDeviceDriver driver)
        => _consecutivePollFailures.TryGetValue(driver, out var count) ? count : 0;
}

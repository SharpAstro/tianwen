using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Sequencing;

/// <summary>
/// A run keeps each main camera at one gain and one offset, from its first frame to its last, so that one set of darks fits every light
/// (<c>docs/architecture/session-invariants.md</c>, "One gain and one offset through the night"). Settled where the run connects a camera
/// (<see cref="SettleCameraSettingsAsync"/>) and held where it starts an exposure (<see cref="StartRunExposureAsync"/>).
/// </summary>
internal partial record Session
{
    /// <summary>
    /// What each telescope's camera is kept at, by its place in the rig; a null is one the camera has not, or cannot say. Empty until the run
    /// connects its cameras.
    /// </summary>
    private (int? Gain, int? Offset)[] _keptCameraSettings = [];

    /// <summary>
    /// The observation the rig takes frames of, whose own gain and offset, where it states them, go over the run's; null outside the
    /// observation loop, so that flats are taken at the run's.
    /// </summary>
    private ScheduledObservation? _observationUnderWay;

    /// <summary>A camera's gain or its offset, which are refused, set and read back alike.</summary>
    private readonly record struct CameraSetting(
        string Name,
        bool Exists,
        Func<int, string?> Refusal,
        Func<int, CancellationToken, ValueTask> SetAsync,
        Func<CancellationToken, ValueTask<int?>> ReadAsync)
    {
        public static CameraSetting GainOf(ICameraDriver camera) => new CameraSetting(
            "gain", camera.HasGain, value => camera.GainRefusal(value),
            (value, ct) => camera.SetGainAsync((short)value, ct), ct => camera.ReadGainAsync(ct));

        public static CameraSetting OffsetOf(ICameraDriver camera) => new CameraSetting(
            "offset", camera.HasOffset, value => camera.OffsetRefusal(value),
            (value, ct) => camera.SetOffsetAsync(value, ct), ct => camera.ReadOffsetAsync(ct));
    }

    /// <summary>
    /// Settles what the run keeps the camera of telescope <paramref name="index"/> at: the gain and offset it was asked for, else the ones the
    /// profile keeps for the camera, else what the camera stands at now. The last was asked for by nobody, so nothing is sent, but it is kept
    /// like the others: a native camera that drops out and comes back stands at 40 % of its range (<c>DALCameraDriver</c>), and the lights
    /// after it would need darks of their own.
    /// </summary>
    /// <exception cref="SessionFailedException">
    /// The camera does not take a value it was asked for, or that an observation states. Said here, in the run's first minute, and not by a
    /// night of lights that no dark fits.
    /// </exception>
    private async ValueTask SettleCameraSettingsAsync(OTA telescope, int index, CancellationToken cancellationToken)
    {
        var camera = telescope.Camera.Driver;
        var address = telescope.Camera.Device.DeviceUri;
        var ofRun = Configuration.CameraSettingsOf(index);

        var gain = await SettleAsync(telescope, camera, CameraSetting.GainOf(camera), ofRun.Gain, address.ProfileGain, static o => o.Gain, cancellationToken).ConfigureAwait(false);
        var offset = await SettleAsync(telescope, camera, CameraSetting.OffsetOf(camera), ofRun.Offset, address.ProfileOffset, static o => o.Offset, cancellationToken).ConfigureAwait(false);

        if (_keptCameraSettings.Length != Setup.Telescopes.Length)
        {
            _keptCameraSettings = new (int? Gain, int? Offset)[Setup.Telescopes.Length];
        }
        _keptCameraSettings[index] = (gain, offset);
        _logger.LogInformation("Telescope #{TelescopeNumber}: the run keeps {Camera} at gain {Gain}, offset {Offset}.",
            index + 1, camera.Name, gain, offset);
    }

    private async ValueTask<int?> SettleAsync(OTA telescope, ICameraDriver camera, CameraSetting setting, int? ofRun, int? ofProfile,
        Func<ScheduledObservation, int?> ofObservation, CancellationToken cancellationToken)
    {
        string Asks(string who, int value) => $"{who} for {setting.Name} {value} on telescope '{telescope.Name}'";

        foreach (var observation in ObservationsAndSpares())
        {
            if (setting.Exists && ofObservation(observation) is { } own && setting.Refusal(own) is { } notForTarget)
            {
                throw new SessionFailedException($"{Asks($"Target {observation.Target.Name} asks", own)}, but {notForTarget}.");
            }
        }

        var (asked, who) = ofRun is null ? (ofProfile, "The profile asks") : (ofRun, "The session's settings ask");
        if (asked is { } value)
        {
            // Not worth a night: a camera without the setting has only the one state to take its frames in.
            if (!setting.Exists)
            {
                _logger.LogWarning("{Asked}, but {Refusal}; its frames are taken without.", Asks(who, value), setting.Refusal(value));
                return null;
            }

            if (setting.Refusal(value) is { } refusal)
            {
                throw new SessionFailedException($"{Asks(who, value)}, but {refusal}.");
            }

            try
            {
                await ResilientInvokeAsync(camera, ct => setting.SetAsync(value, ct), ResilientCallOptions.AbsoluteMove, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SessionFailedException($"{Asks(who, value)}, but {camera.Name} could not be set to it: {ex.Message}", ex);
            }
        }

        int? read;
        try
        {
            read = await ResilientInvokeAsync(camera, setting.ReadAsync, ResilientCallOptions.IdempotentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The {Setting} of {Camera} could not be read at the start of the run.", setting.Name, camera.Name);
            read = null;
        }

        // Read back, because a driver may drop a value without a word (Canon's does), as a dark run reads back its own (DarkFrameRun).
        return asked is { } wanted && read is { } stands && stands != wanted
            ? throw new SessionFailedException($"{Asks(who, wanted)}, but {camera.Name} reads {stands} after it was set.")
            : asked ?? read;
    }

    /// <summary>
    /// The gain the frames of telescope <paramref name="telescopeIndex"/> are taken at, to compare them by. A camera with a gain that will not
    /// say it is taken to stand where the run keeps it, so that one lost answer gives no target up: one whose read throws, after the resilient call
    /// has tried again, and one that answers <see cref="short.MinValue"/>, as a native camera does whose gain is outside the range its SDK gives.
    /// <see cref="short.MinValue"/> where neither is known.
    /// </summary>
    internal async ValueTask<short> GainOfFramesAsync(int telescopeIndex, CancellationToken cancellationToken)
    {
        var camera = Setup.Telescopes[telescopeIndex].Camera.Driver;
        Exception? failure = null;
        try
        {
            var read = await ResilientInvokeAsync(camera, camera.GetGainAsync, ResilientCallOptions.IdempotentRead, cancellationToken).ConfigureAwait(false);
            if (read != short.MinValue || !camera.HasGain)
            {
                return read;
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            failure = ex;
        }

        var kept = telescopeIndex < _keptCameraSettings.Length ? _keptCameraSettings[telescopeIndex].Gain : null;
        var gain = (short)((_observationUnderWay?.Gain ?? kept) ?? short.MinValue);
        _logger.LogWarning(failure, "The gain of {Camera} could not be read; going on with the one the run keeps it at, {Gain}.", camera.Name, gain);
        return gain;
    }

    private IEnumerable<ScheduledObservation> ObservationsAndSpares()
    {
        for (var i = 0; i < Observations.Count; i++)
        {
            yield return Observations[i];
            foreach (var spare in Observations.GetSparesForSlot(i))
            {
                yield return spare;
            }
        }
    }

    /// <summary>
    /// Says which observation the rig takes frames of from here on: every camera writes its target into its headers, and an observation that
    /// states a gain or an offset has its frames taken at them.
    /// </summary>
    private void TakeFramesOf(ScheduledObservation observation)
    {
        _observationUnderWay = observation;
        foreach (var telescope in Setup.Telescopes)
        {
            telescope.Camera.Driver.Target = observation.Target;
        }
    }

    /// <summary>
    /// Starts an exposure of the run on the camera of telescope <paramref name="telescopeIndex"/>, which is first seen to stand at the gain and
    /// offset the run keeps it at and to be cooled (<see cref="KeepCooledAsync"/>), and set back where it is not. Every exposure of a run starts here but the rough focus's, which is
    /// taken at a high gain of its own and puts the camera's back when it has seen its stars.
    /// </summary>
    /// <remarks>The look is part of the resilient call, behind its reconnect: that is what loses the settings.</remarks>
    private ValueTask<DateTimeOffset> StartRunExposureAsync(int telescopeIndex, TimeSpan duration, FrameType frameType, CancellationToken cancellationToken)
    {
        var camera = Setup.Telescopes[telescopeIndex].Camera.Driver;
        return ResilientInvokeAsync(camera, StartAsync, ResilientCallOptions.NonIdempotentAction, cancellationToken);

        async ValueTask<DateTimeOffset> StartAsync(CancellationToken ct)
        {
            var kept = telescopeIndex < _keptCameraSettings.Length ? _keptCameraSettings[telescopeIndex] : default;
            await KeepAsync(camera, CameraSetting.GainOf(camera), _observationUnderWay?.Gain ?? kept.Gain, ct).ConfigureAwait(false);
            await KeepAsync(camera, CameraSetting.OffsetOf(camera), _observationUnderWay?.Offset ?? kept.Offset, ct).ConfigureAwait(false);
            await KeepCooledAsync(telescopeIndex, ct).ConfigureAwait(false);
            return await camera.StartExposureAsync(duration, frameType, ct).ConfigureAwait(false);
        }
    }

    /// <remarks>A camera that does not answer here is exposed as it stands: its frame says in its header what it was taken at, and is worth more than none.</remarks>
    private async ValueTask KeepAsync(ICameraDriver camera, CameraSetting setting, int? value, CancellationToken cancellationToken)
    {
        if (value is not { } wanted || !setting.Exists)
        {
            return;
        }

        try
        {
            var read = await setting.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (read == wanted)
            {
                return;
            }

            await setting.SetAsync(wanted, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("{Camera} stood at {Setting} {Read}; set to {Wanted} for the exposure to come.", camera.Name, setting.Name, read, wanted);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "{Camera} could not be kept at {Setting} {Wanted}; the exposure is taken as it stands.", camera.Name, setting.Name, wanted);
        }
    }
}

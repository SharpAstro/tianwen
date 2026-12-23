namespace TianWen.Lib.Devices.Ascom;

using System;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Devices.Ascom.ComInterop;
using TianWen.Lib.Extensions;

[SupportedOSPlatform("windows")]
internal class AscomCoverCalibratorDriver : AscomDeviceDriverBase, ICoverDriver
{
    private readonly AscomDispatchCoverCalibrator _coverCalibrator;

    internal AscomCoverCalibratorDriver(AscomDevice device, IServiceProvider sp) : base(device, sp)
    {
        _coverCalibrator = new AscomDispatchCoverCalibrator(_dispatchDevice.Dispatch);
    }

    protected override ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        MaxBrightness = SafeGet(() => _coverCalibrator.MaxBrightness, 0);
        _hasBrightness = Answers(() => _coverCalibrator.Brightness, "brightness");
        return ValueTask.FromResult(true);
    }

    /// <summary>Whether the device gave a brightness at the connect: a cover without a calibrator has none.</summary>
    private bool _hasBrightness;

    public int MaxBrightness { get; private set; }

    public async Task BeginCalibratorOn(int brightness, CancellationToken cancellationToken = default)
    {
        if (!Connected)
        {
            throw new InvalidOperationException("Cover is not connected");
        }
        else if (brightness < 0 || brightness > MaxBrightness)
        {
            throw new ArgumentOutOfRangeException(nameof(brightness), brightness, $"Brightness out of range (0..{MaxBrightness})");
        }
        // A device that does not say whether it is ready is told to light all the same, and refuses that itself where it cannot.
        else if (!await Logger.CatchAsync(((ICoverDriver)this).IsCalibrationReadyAsync, cancellationToken, true))
        {
            throw new InvalidOperationException("Cover is not ready");
        }
        else
        {
            await SafeTask(() => _coverCalibrator.CalibratorOn(brightness));
        }
    }

    public Task BeginCalibratorOff(CancellationToken cancellationToken = default)
        => SafeTask(() => _coverCalibrator.CalibratorOff());

    public ValueTask<int> GetBrightnessAsync(CancellationToken cancellationToken = default)
        => Connected && _hasBrightness ? ReadOrFaultAsync(() => _coverCalibrator.Brightness, "brightness", 0) : ValueTask.FromResult(0);

    // Unknown is a state a device reports of itself (its cover was just powered on), so one that does not answer faults and is not given it.
    public ValueTask<CoverStatus> GetCoverStateAsync(CancellationToken cancellationToken = default)
        => Connected ? ReadOrFaultAsync(() => (CoverStatus)_coverCalibrator.CoverState, "cover state", CoverStatus.Unknown) : ValueTask.FromResult(CoverStatus.Unknown);

    public ValueTask<CalibratorStatus> GetCalibratorStateAsync(CancellationToken cancellationToken = default)
        => Connected
            ? ReadOrFaultAsync(() => (CalibratorStatus)_coverCalibrator.CalibratorState, "calibrator state", CalibratorStatus.Unknown)
            : ValueTask.FromResult(CalibratorStatus.Unknown);

    public Task BeginClose(CancellationToken cancellationToken = default)
        => SafeTask(() => _coverCalibrator.CloseCover());

    public Task BeginOpen(CancellationToken cancellationToken = default)
        => SafeTask(() => _coverCalibrator.OpenCover());
}

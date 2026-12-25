using System;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Devices.DAL;
using ZWOptical.SDK;
using static ZWOptical.SDK.EAFFocuser;
using static ZWOptical.SDK.EAFFocuser.EAF_ERROR_CODE;

namespace TianWen.Lib.Devices.ZWO;

/// <remarks>
/// What the open focuser's SDK does not say is a fault and never a value (<c>docs/architecture/driver-resilience.md</c>). A focuser that is closed, or
/// closing, is not asked: it has no position, does not move and has no temperature.
/// </remarks>
internal class ZWOFocuserDriver(ZWODevice device, IServiceProvider sp) : DALDeviceDriverBase<ZWODevice, EAF_INFO>(device, sp), IFocuserDriver
{
    public override string? DriverInfo => $"ZWO Electronic Focuser Driver v{DriverVersion}";

    protected override INativeDeviceIterator<EAF_INFO> NewIterator() => new DeviceIterator<EAF_INFO>();

    protected override ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        using var sdk = EnterSdk();
        if (sdk.Entered)
        {
            MaxStep = EAFGetMaxStep(ConnectionId, out var maxStep) is EAF_SUCCESS ? maxStep : _deviceInfo.MaxStep;
        }

        return ValueTask.FromResult(sdk.Entered);
    }

    public bool Absolute => true;

    public ValueTask<bool> GetIsMovingAsync(CancellationToken cancellationToken = default)
        => ReadAsync(static id => (EAFIsMoving(id, out var isMoving, out _), isMoving), "moving state", false);

    /// <summary>The whole travel: the SDK takes any target within it.</summary>
    public int MaxIncrement => MaxStep;

    /// <summary>
    /// The greatest position that was set in the focuser, else its model's. Read once, at the connect: the SDK does not say it while the focuser moves.
    /// </summary>
    public int MaxStep { get; private set; }

    public ValueTask<int> GetPositionAsync(CancellationToken cancellationToken = default)
        => ReadAsync(static id => (EAFGetPosition(id, out var position), position), "position", FocuserPositions.None);

    public bool CanGetStepSize => false;

    public double StepSize => throw new ZWODriverException(EAF_ERROR_NOT_SUPPORTED, "Step size is not supported");

    public ValueTask<bool> GetTempCompAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(false);

    public ValueTask SetTempCompAsync(bool value, CancellationToken cancellationToken = default)
        => throw new ZWODriverException(EAF_ERROR_NOT_SUPPORTED, "Temperature compensation is not supported");

    public bool TempCompAvailable => false;

    public int BacklashStepsIn { get; set; } = -1;

    public int BacklashStepsOut { get; set; } = -1;

    /// <summary>NaN as well where the focuser has no usable temperature, which its SDK says with a general error.</summary>
    public ValueTask<double> GetTemperatureAsync(CancellationToken cancellationToken = default)
        => ReadAsync(static id => EAFGetTemp(id, out var celsius) is var code && code is EAF_ERROR_GENERAL_ERROR ? (EAF_SUCCESS, double.NaN) : (code, celsius),
            "temperature", double.NaN);

    public override string? Description { get; } = $"ZWO EAF driver using C# SDK wrapper v{EAFGetSDKVersion()}";

    public Task BeginHaltAsync(CancellationToken cancellationToken = default)
        => CommandAsync(EAFStop, $"Failed to halt {Name}");

    public Task BeginMoveAsync(int position, CancellationToken cancellationToken = default)
        => CommandAsync(id => EAFMove(id, position), $"Failed to move {Name} to {position}");

    /// <summary>What the open focuser's SDK says; <paramref name="whereNotOpen"/> where the focuser is closed, or closing.</summary>
    private ValueTask<T> ReadAsync<T>(Func<int, (EAF_ERROR_CODE Code, T Value)> read, string what, T whereNotOpen)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            return ConnectionLost ? ValueTask.FromException<T>(ConnectionGone()) : ValueTask.FromResult(whereNotOpen);
        }

        var (code, value) = read(ConnectionId);
        return code is EAF_SUCCESS
            ? ValueTask.FromResult(value)
            : ValueTask.FromException<T>(Refused(code, $"Failed to get the {what} of {Name}"));
    }

    private Task CommandAsync(Func<int, EAF_ERROR_CODE> command, string refusal)
    {
        using var sdk = EnterSdk();
        var code = sdk.Entered ? command(ConnectionId) : EAF_ERROR_CLOSED;
        return code is EAF_SUCCESS ? Task.CompletedTask : Task.FromException(Refused(code, refusal));
    }

    /// <summary>The fault of a call that did not succeed, noting where its code says that the focuser itself is gone (<see cref="IDeviceDriver.ConnectionLost"/>).</summary>
    private Exception Refused(EAF_ERROR_CODE code, string refusal)
    {
        if (ZWODriverException.SaysGone(code))
        {
            NoteConnectionLost($"its SDK answers {code}");
        }
        return ZWODriverException.ForRefused(code, refusal);
    }
}

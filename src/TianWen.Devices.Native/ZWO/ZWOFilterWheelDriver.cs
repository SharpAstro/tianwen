using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.DAL;
using TianWen.Lib.Devices.DAL;
using ZWOptical.SDK;
using static ZWOptical.SDK.EFWFilter;
using static ZWOptical.SDK.EFWFilter.EFW_ERROR_CODE;

namespace TianWen.Lib.Devices.ZWO;

internal class ZWOFilterWheelDriver(ZWODevice device, IServiceProvider sp) : DALDeviceDriverBase<ZWODevice, EFW_INFO>(device, sp), IFilterWheelDriver
{
    private int? _filterCount = null;

    public IReadOnlyList<InstalledFilter> Filters
    {
        get
        {
            if (_filterCount is { } filterCount && filterCount > 0)
            {
                var filters = new List<InstalledFilter>(filterCount);

                for (var i = 0; i < filterCount; i++)
                {
                    filters.Add(new InstalledFilter(_device.Query[DeviceQueryKeyExtensions.FilterKey(i + 1)] ?? $"Filter {i + 1}",
                        int.TryParse(_device.Query[DeviceQueryKeyExtensions.FilterOffsetKey(i + 1)], out int focusOffset) ? focusOffset : 0));
                }

                return filters;
            }

            return [];
        }
    }

    public override string? DriverInfo => $"ZWO Electronic Filter Wheel Driver v{DriverVersion}";

    protected override INativeDeviceIterator<EFW_INFO> NewIterator() => new DeviceIterator<EFW_INFO>();

    protected override ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        _filterCount = _deviceInfo.NumberOfSlots;
        if (_filterCount > 0)
        {
            return ValueTask.FromResult(true);
        }
        else
        {
            // Not closed here: the connect that called this closes what it opened when an init fails
            // (DeviceDriverBase.ReleaseFailedConnectionAsync), through the SDK gate (#1758); closing here too closed it twice.
            return ValueTask.FromResult(false);
        }
    }

    /// <remarks>
    /// -1 is a wheel that turns, which its SDK says itself, so one the SDK does not answer for is a fault and never -1
    /// (<c>docs/architecture/driver-resilience.md</c>).
    /// </remarks>
    public ValueTask<int> GetPositionAsync(CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        if (!sdk.Entered)
        {
            return ConnectionLost ? ValueTask.FromException<int>(ConnectionGone()) : ValueTask.FromResult(-1);
        }

        return EFWGetPosition(ConnectionId, out var position) is var code and not EFW_SUCCESS
            ? ValueTask.FromException<int>(Refused(code, $"Failed to get the position of {Name}"))
            : ValueTask.FromResult(position);
    }

    public Task BeginMoveAsync(int position, CancellationToken cancellationToken = default)
    {
        using var sdk = EnterSdk();
        var code = sdk.Entered ? EFWSetPosition(ConnectionId, position) : EFW_ERROR_CLOSED;
        return code is EFW_SUCCESS
            ? Task.CompletedTask
            : Task.FromException(Refused(code, $"Failed to turn {Name} to position {position}"));
    }

    /// <summary>The fault of a call that did not succeed, noting where its code says that the wheel itself is gone (<see cref="IDeviceDriver.ConnectionLost"/>).</summary>
    private Exception Refused(EFW_ERROR_CODE code, string refusal)
    {
        if (ZWODriverException.SaysGone(code))
        {
            NoteConnectionLost($"its SDK answers {code}");
        }
        return ZWODriverException.ForRefused(code, refusal);
    }

    public override string? Description { get; } = $"ZWO EFW driver using C# SDK wrapper v{EFWGetSDKVersion()}";
}

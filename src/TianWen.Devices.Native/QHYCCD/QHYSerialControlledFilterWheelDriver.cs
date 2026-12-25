using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices.QHYCCD;

/// <summary>
/// Device info wrapper for the serial connection used by <see cref="QHYSerialControlledFilterWheelDriver"/>.
/// </summary>
internal record struct QHYSerialFilterWheelInfo(QhyCfw3Connection? Wheel);

/// <summary>
/// Filter wheel driver for standalone QHY CFW (e.g. QHYCFW3) connected via USB-to-serial.
/// Uses the QHYCFW3 ASCII protocol: single-char hex goto commands, VRS/MXP/NOW queries (<see cref="QhyCfw3Connection"/>,
/// <c>docs/architecture/qhy-serial-protocols.md</c>).
/// </summary>
/// <remarks>
/// -1 is a wheel that turns, so one that is connected and does not answer is an <see cref="IOException"/> and never -1
/// (<c>docs/architecture/driver-resilience.md</c>).
/// </remarks>
internal class QHYSerialControlledFilterWheelDriver(QHYDevice device, IServiceProvider serviceProvider)
    : DeviceDriverBase<QHYDevice, QHYSerialFilterWheelInfo>(device, serviceProvider), IFilterWheelDriver
{
    /// <summary>
    /// How often a wheel is asked its firmware at a connect, 2 s apart: 24 s, since for about 17 s after it was switched on, or reset by the port
    /// being opened, a wheel looks for its first slot and hears nothing.
    /// </summary>
    internal const int FirmwareAsks = 12;

    private int _filterCount;

    /// <summary>The turn under way, for a test to wait for (<see cref="QhyCfw3Connection.Turn"/>).</summary>
    internal Task Turn => _deviceInfo.Wheel?.Turn ?? Task.CompletedTask;

    public IReadOnlyList<InstalledFilter> Filters
    {
        get
        {
            if (_filterCount > 0)
            {
                var filters = new List<InstalledFilter>(_filterCount);

                for (var i = 0; i < _filterCount; i++)
                {
                    filters.Add(new InstalledFilter(_device.Query[DeviceQueryKeyExtensions.FilterKey(i + 1)] ?? $"Filter {i + 1}",
                        int.TryParse(_device.Query[DeviceQueryKeyExtensions.FilterOffsetKey(i + 1)], out int focusOffset) ? focusOffset : 0));
                }

                return filters;
            }

            return [];
        }
    }

    public override string? DriverInfo => $"QHY Serial Filter Wheel Driver v{DriverVersion}";

    public override string? Description => "QHY QHYCFW3 serial protocol driver";

    protected override async Task<(bool Success, int ConnectionId, QHYSerialFilterWheelInfo DeviceInfo)> DoConnectDeviceAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await _device.ConnectSerialDeviceAsync(External, Logger, TimeProvider, QhyCfw3Connection.Baud, Encoding.ASCII, cancellationToken) is { IsOpen: true } conn)
            {
                return (true, CONNECTION_ID_EXCLUSIVE, new QHYSerialFilterWheelInfo(new QhyCfw3Connection(conn)));
            }
        }
        catch (Exception ex) when (ex is not SerialPortTakenException)
        {
            Logger.LogError(ex, "Failed to open serial port for QHY filter wheel {DeviceId}", _device.DeviceId);
        }

        return (false, CONNECTION_ID_UNKNOWN, default(QHYSerialFilterWheelInfo));
    }

    protected override async Task<bool> DoDisconnectDeviceAsync(int connectionId, CancellationToken cancellationToken)
    {
        if (_deviceInfo.Wheel is { } wheel)
        {
            await wheel.TryCloseAsync();
        }
        return true;
    }

    /// <inheritdoc/>
    protected override bool TransportIsLost => _deviceInfo.Wheel is not { CanExchange: true };

    protected override async ValueTask<bool> InitDeviceAsync(CancellationToken cancellationToken)
    {
        if (_deviceInfo.Wheel is not { } wheel)
        {
            return false;
        }

        var firmware = await wheel.ReadFirmwareAsync(FirmwareAsks, cancellationToken)
            ?? throw new IOException($"{Name}: no valid reply to the question for its firmware. A QHYCFW3 hears its USB port only in USB mode "
                + "(the button inside its case; the light flashes red when it is switched on), and only firmware of September 2014 or later knows the question");
        _filterCount = await wheel.ReadSlotCountAsync(cancellationToken) ?? throw NoValidReply("how many slots it has");

        Logger.LogInformation("QHYCFW3 connected: firmware={Firmware}, slots={Slots}", firmware, _filterCount);
        return true;
    }

    public async ValueTask<int> GetPositionAsync(CancellationToken cancellationToken = default)
        => Connected && _deviceInfo.Wheel is { } wheel
            ? await wheel.ReadSlotAsync(cancellationToken) ?? throw NoValidReply("where it stands")
            : QhyCfw3Connection.Turning;

    public async Task BeginMoveAsync(int position, CancellationToken cancellationToken = default)
    {
        if (!Connected || _deviceInfo.Wheel is not { } wheel)
        {
            throw new QHYDriverException($"{Name} is not connected");
        }

        if (position < 0 || position >= _filterCount)
        {
            throw new ArgumentOutOfRangeException(nameof(position), position, $"{Name} has slots 0 to {_filterCount - 1}");
        }

        if (!await wheel.TurnToAsync(position, cancellationToken))
        {
            throw new IOException($"{Name}: its port did not take a turn to slot {position}");
        }
    }

    private IOException NoValidReply(string to) => new($"{Name}: no valid reply to {to}");
}

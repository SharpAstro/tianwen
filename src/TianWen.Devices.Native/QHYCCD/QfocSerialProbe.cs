using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.Discovery;

namespace TianWen.Lib.Devices.QHYCCD;

/// <summary>
/// Serial probe for QFOC focusers (Standard + High Precision): the handshake of <see cref="QfocConnection.IdentifyAsync"/>,
/// asked twice, which takes 1.2 s where nobody answers, within the 1500ms budget.
/// </summary>
internal sealed class QfocSerialProbe : ISerialProbe
{
    public string Name => "QFOC";
    public int BaudRate => QfocConnection.Baud;
    public Encoding Encoding => Encoding.ASCII;
    public ProbeExclusivity Exclusivity => ProbeExclusivity.Shared;
    // JSON response is terminated by '}': QfocConnection reads with TryReadTerminatedAsync.
    public ProbeFraming Framing => ProbeFraming.BraceTerminated;
    public TimeSpan Budget => TimeSpan.FromMilliseconds(1500);
    public int MaxAttempts => 1;

    private static readonly IReadOnlyCollection<string> _hosts = [nameof(QHYDevice)];
    public IReadOnlyCollection<string> MatchesDeviceHosts => _hosts;

    public async ValueTask<SerialProbeMatch?> ProbeAsync(string port, ISerialConnection conn, CancellationToken cancellationToken)
    {
        if (await new QfocConnection(conn).IdentifyAsync(asks: 2, cancellationToken) is not var (firmwareVersion, boardVersion))
        {
            return null;
        }

        var portWithoutPrefix = ISerialConnection.RemoveProtoPrrefix(port);
        var deviceId = $"QFOC_{portWithoutPrefix}";
        var displayName = $"QFOC (FW {firmwareVersion}, Board {boardVersion}) on {portWithoutPrefix}";

        var portParam = $"{DeviceQueryKey.Port.Key}={Uri.EscapeDataString(port)}";
        var uri = new Uri($"{DeviceType.Focuser}://{typeof(QHYDevice).Name}/{deviceId}?{portParam}#{displayName}");

        // The firmware is evidence, never identity (#2040).
        return new SerialProbeMatch(port, uri.WithQueryValues((DeviceQueryKey.Firmware.Key, firmwareVersion)));
    }
}

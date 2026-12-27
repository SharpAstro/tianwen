using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.Alpaca;

/// <summary>
/// Discovers Alpaca servers via UDP broadcast on port 32227, then queries
/// each server's management API for configured devices. A local-only process
/// (<see cref="LocalOnlyMode"/>) asks loopback alone, so a server on this machine (a simulator) is still found.
/// </summary>
internal class AlpacaDeviceSource(AlpacaClient alpacaClient, ILogger<AlpacaDeviceSource> logger, LocalOnlyMode localOnly, ITimeProvider timeProvider) : IDeviceSource<AlpacaDevice>
{
    internal const int AlpacaDiscoveryPort = 32227;
    private static readonly byte[] DiscoveryMessage = Encoding.ASCII.GetBytes("alpacadiscovery1");

    /// <summary>
    /// Where discovery asks, and from where: the broadcast address, from a socket the OS binds on every interface
    /// (<c>Bind</c> null); or, in a local-only process, loopback, from a socket bound to loopback.
    /// </summary>
    internal (IPEndPoint? Bind, IPEndPoint Target) DiscoveryEndpoints => localOnly.MayBindTheNetwork
        ? (null, new IPEndPoint(IPAddress.Broadcast, AlpacaDiscoveryPort))
        : (new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, AlpacaDiscoveryPort));

    /// <summary>The discovery exchange over <see cref="DiscoveryEndpoints"/>. A seam for a test, which must not send it.</summary>
    internal Func<IPEndPoint?, IPEndPoint, CancellationToken, Task<List<(string Host, int Port)>>> AskForServersAsync { get; init; } = (bind, target, ct) => DiscoverServersAsync(bind, target, timeProvider, DefaultAnswerWindow, ct);

    /// <summary>How long discovery listens for answers to its broadcast.</summary>
    internal static readonly TimeSpan DefaultAnswerWindow = TimeSpan.FromSeconds(2);

    private static readonly HashSet<DeviceType> SupportedDeviceTypes =
    [
        DeviceType.Camera,
        DeviceType.CoverCalibrator,
        DeviceType.FilterWheel,
        DeviceType.Focuser,
        DeviceType.Switch,
        DeviceType.Telescope
    ];

    private Dictionary<DeviceType, List<AlpacaDevice>> _devices = [];

    public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken = default)
    {
        // Alpaca is HTTP-based and works on all platforms
        return ValueTask.FromResult(true);
    }

    public IEnumerable<DeviceType> RegisteredDeviceTypes => SupportedDeviceTypes;

    public IEnumerable<AlpacaDevice> RegisteredDevices(DeviceType deviceType) =>
        _devices.TryGetValue(deviceType, out var devices) ? devices : [];

    public async ValueTask DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var (bind, target) = DiscoveryEndpoints;
        var servers = await AskForServersAsync(bind, target, cancellationToken);
        var devices = new Dictionary<DeviceType, List<AlpacaDevice>>();

        foreach (var (host, port) in servers)
        {
            try
            {
                var baseUrl = $"http://{host}:{port}";
                var configuredDevices = await alpacaClient.GetConfiguredDevicesAsync(baseUrl, cancellationToken);

                if (configuredDevices is null)
                {
                    continue;
                }

                foreach (var configured in configuredDevices)
                {
                    var deviceType = DeviceTypeHelper.TryParseDeviceType(configured.DeviceType);
                    if (deviceType is DeviceType.Unknown || !SupportedDeviceTypes.Contains(deviceType))
                    {
                        continue;
                    }

                    if (!devices.TryGetValue(deviceType, out var list))
                    {
                        list = [];
                        devices[deviceType] = list;
                    }

                    list.Add(new AlpacaDevice(deviceType, configured.UniqueID, host, port, configured.DeviceNumber, configured.DeviceName)
                    {
                        Client = alpacaClient
                    });
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed to query Alpaca server at {Host}:{Port}: {ErrorMessage}", host, port, e.Message);
            }
        }

        Interlocked.Exchange(ref _devices, devices);
    }

    /// <summary>
    /// Sends the discovery message to <paramref name="target"/> from a socket bound to <paramref name="bind"/> (the OS
    /// binds one on every interface when null) and collects server responses.
    /// Resolves IP addresses to hostnames via reverse DNS for stable identification.
    /// </summary>
    internal static async Task<List<(string Host, int Port)>> DiscoverServersAsync(IPEndPoint? bind, IPEndPoint target, ITimeProvider timeProvider, TimeSpan answerWindow, CancellationToken cancellationToken)
    {
        var servers = new List<(string Host, int Port)>();
        var seen = new HashSet<(IPAddress Address, int Port)>();

        try
        {
            using var udpClient = bind is { } local ? new UdpClient(local) : new UdpClient();
            udpClient.EnableBroadcast = target.Address.Equals(IPAddress.Broadcast);

            await udpClient.SendAsync(DiscoveryMessage, target, cancellationToken);

            // Wait for responses until the window closes, on the injected clock.
            using var window = timeProvider.CancelAfter(answerWindow);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);

            while (!timeoutCts.Token.IsCancellationRequested)
            {
                try
                {
                    var result = await udpClient.ReceiveAsync(timeoutCts.Token);
                    // A server that answers more than once is one server.
                    if (seen.Count < MdnsPacket.MostFound && PortOf(result.Buffer) is { } port && seen.Add((result.RemoteEndPoint.Address, port)))
                    {
                        var host = await HostOfAsync(result.RemoteEndPoint.Address);
                        servers.Add((host, port));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (SocketException)
        {
            // UDP broadcast not available (e.g. no network interface)
        }

        return servers;
    }

    /// <summary>
    /// The port an answer to the discovery message names; null for a packet that is no such answer. Anybody on the network may send one,
    /// and it ends no search.
    /// </summary>
    internal static int? PortOf(byte[] answer)
    {
        try
        {
            return JsonSerializer.Deserialize(Encoding.UTF8.GetString(answer), AlpacaJsonSerializerContext.Default.AlpacaDiscoveryResponse) is { AlpacaPort: > 0 and <= ushort.MaxValue } discovery
                ? discovery.AlpacaPort
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The host an answering server is named by in its device URI: its FQDN by reverse DNS lookup, falling back to the IP
    /// address string if resolution fails. A LOOPBACK server (the one a local-only process asks) is named by its address,
    /// never looked up: the lookup answers whatever the hosts file maps loopback to (kubernetes.docker.internal on a
    /// machine with Docker), which is not a name for this machine's loopback. The host is not the device's identity (its
    /// key is the server's UniqueID), so a profile matches the device however it is named.
    /// </summary>
    internal static async Task<string> HostOfAsync(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return address.ToString();
        }

        try
        {
            var hostEntry = await Dns.GetHostEntryAsync(address);
            if (!string.IsNullOrEmpty(hostEntry.HostName))
            {
                return hostEntry.HostName;
            }
        }
        catch (SocketException)
        {
            // Reverse DNS lookup not available: fall through to IP string
        }

        return address.ToString();
    }
}

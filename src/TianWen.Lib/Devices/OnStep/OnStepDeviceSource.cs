using Microsoft.Extensions.Logging;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.Meade;

namespace TianWen.Lib.Devices.OnStep;

/// <summary>
/// Discovers OnStep / OnStepX mounts via two transports:
/// <list type="bullet">
///   <item><description>Serial: handled by <see cref="OnStepSerialProbe"/> inside the central
///         <see cref="Discovery.ISerialProbeService"/>. This class reads the published matches.</description></item>
///   <item><description>WiFi: mDNS scan for <c>_telescope._tcp.local</c> then TCP probe on port 9999; 
///         still implemented here because it uses a different transport and shouldn't compete
///         with serial-port enumeration for the central probe service's budget. Not in a local-only
///         process (<see cref="LocalOnlyMode"/>).</description></item>
/// </list>
/// In both cases the probe matches the OnStep product-name signature (regex <c>^On[-]?Step</c>).
/// Stable device IDs derive from a UUID stashed in an unused site-name slot; the same UUID is
/// read over serial and TCP, so a mount's deviceId is transport-independent.
/// </summary>
internal partial class OnStepDeviceSource(
    ILogger<OnStepDeviceSource> logger,
    Discovery.ISerialProbeService probeService,
    LocalOnlyMode localOnly,
    ITimeProvider timeProvider) : IDeviceSource<OnStepDevice>
{
    private Dictionary<DeviceType, List<OnStepDevice>>? _cachedDevices;

    public ValueTask<bool> CheckSupportAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);

    internal static readonly Regex SupportedProductsRegex = GenSupportedProductsRegex();
    internal static readonly ReadOnlyMemory<byte> HashTerminator = "#"u8.ToArray();

    // mDNS wire constants: same multicast group as Canon, different service name.
    private static readonly IPAddress MdnsMulticast = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;
    /// <summary>How long the mDNS scan listens for answers, on the injected clock.</summary>
    internal TimeSpan MdnsTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long one WiFi host is given to connect and say what it is, on the injected clock.</summary>
    internal TimeSpan TcpProbeTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Pre-built DNS PTR query for <c>_telescope._tcp.local</c>; the service the
    /// OnStep ESP32 SmartHand Controller and most other LX200-over-WiFi bridges advertise.
    /// 12-byte header + QNAME + QTYPE(PTR) + QCLASS(IN+QU bit).
    /// </summary>
    private static readonly byte[] TelescopeMdnsQuery =
    [
        // DNS header: ID=0, Flags=0, QDCOUNT=1, ANCOUNT=0, NSCOUNT=0, ARCOUNT=0
        0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        // QNAME: _telescope._tcp.local
        0x0A, (byte)'_', (byte)'t', (byte)'e', (byte)'l', (byte)'e', (byte)'s', (byte)'c', (byte)'o', (byte)'p', (byte)'e',
        0x04, (byte)'_', (byte)'t', (byte)'c', (byte)'p',
        0x05, (byte)'l', (byte)'o', (byte)'c', (byte)'a', (byte)'l',
        0x00, // root label
        // QTYPE = PTR (12), QCLASS = IN with QU bit (0x8001)
        0x00, 0x0C, 0x80, 0x01
    ];

    public async ValueTask DiscoverAsync(CancellationToken cancellationToken = default)
    {
        var devices = new Dictionary<DeviceType, List<OnStepDevice>>();

        // Serial discovery is owned by OnStepSerialProbe running inside the central
        // ISerialProbeService (already completed before DiscoverAsync runs). Each match
        // is a fully-formed OnStepDevice URI, just materialise it.
        var serialMatches = probeService.ResultsFor("OnStep");
        if (serialMatches.Count > 0)
        {
            var list = devices[DeviceType.Mount] = [];
            foreach (var match in serialMatches)
            {
                list.Add(new OnStepDevice(match.DeviceUri));
            }
        }

        // WiFi discovery via mDNS: different transport, stays here.
        await DiscoverWifiAsync(devices, cancellationToken);

        Interlocked.Exchange(ref _cachedDevices, devices);
    }

    /// <summary>
    /// The mDNS scan for <c>_telescope._tcp.local</c>, which binds the shared mDNS port on every interface and joins its
    /// multicast group. A seam for a test, which must not bind it.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task<IReadOnlyList<(string InstanceName, string IpAddr)>>> ScanMdnsAsync { get; init; } = (timeout, ct) => ScanTelescopeMdnsAsync(timeout, timeProvider, ct);

    /// <summary>
    /// Adds the OnStep mounts on the network to <paramref name="devices"/>: found by mDNS, then asked over TCP. None in a
    /// local-only process (<see cref="LocalOnlyMode"/>), which scans nothing: the serial matches are its mounts.
    /// </summary>
    internal async Task DiscoverWifiAsync(Dictionary<DeviceType, List<OnStepDevice>> devices, CancellationToken cancellationToken)
    {
        if (!localOnly.MayBindTheNetwork)
        {
            logger.LogDebug("OnStep WiFi discovery skipped: this process is local-only ({EnvVar})", LocalOnlyMode.EnvironmentVariable);
            return;
        }

        try
        {
            var mdnsHits = await ScanMdnsAsync(MdnsTimeout, cancellationToken);
            foreach (var (instanceName, ipAddr) in mdnsHits)
            {
                // Out of the scan's time: what was found so far counts.
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                try
                {
                    await QueryWifiHostAsync(devices, instanceName, ipAddr, OnStepDevice.DefaultTcpPort, cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "OnStep WiFi probe failed for {Host}", ipAddr);
                }
            }
            logger.LogDebug("OnStep mDNS scan found {Count} _telescope._tcp.local responder(s)", mdnsHits.Count);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "OnStep mDNS WiFi discovery failed");
        }
    }

    internal static async Task<(string? ProductName, string? ProductNumber, List<string> Sites, string? UUID)> TryGetMountInfo(ISerialConnection serialDevice, CancellationToken cancellationToken)
    {
        const string uuidPrefix = "TW@";
        const string unusedSiteName = "<AN UNUSED SITE>";
        const int maxSiteLength = 15;

        using var @lock = await serialDevice.WaitAsync(cancellationToken);

        var productName = await TryReadTerminatedAsync(":GVP#");

        if (productName?.TrimEnd() is not { Length: > 1})
        {
            return (null, null, [], null);
        }

        var productNumber = await TryReadTerminatedAsync(":GVN#");

        string? uuid = null;
        var sites = new List<string>();
        for (var siteNo = 4; siteNo >= 1; siteNo--)
        {
            var siteChar = (char)('M' + siteNo - 1);
            var siteName = await TryReadTerminatedAsync($":G{siteChar}#");

            var trimmed = siteName?.TrimEnd();
            if (trimmed is null || trimmed.Length is 0)
            {
                continue;
            }

            if (trimmed.Length is maxSiteLength && trimmed.StartsWith(uuidPrefix))
            {
                uuid ??= trimmed[uuidPrefix.Length..];
            }
            else if (trimmed is unusedSiteName && uuid is null)
            {
                using var random = ArrayPoolHelper.Rent<byte>((maxSiteLength - uuidPrefix.Length) * 3 / 4);
                Random.Shared.NextBytes(random);
                var newUuid = Base64UrlSafe.Base64UrlEncode(random);

                if (await serialDevice.TryWriteAsync($":S{siteChar}TW@{newUuid}#", cancellationToken) &&
                    await serialDevice.TryReadExactlyAsync(1, cancellationToken) is "1")
                {
                    uuid = newUuid;
                }
            }
            else
            {
                sites.Add(trimmed);
            }
        }

        sites.Reverse();

        return (productName, productNumber, sites, uuid);

        async Task<string?> TryReadTerminatedAsync(string command)
        {
            if (await serialDevice.TryWriteAsync(command, cancellationToken))
            {
                return await serialDevice.TryReadTerminatedAsync(HashTerminator, cancellationToken);
            }

            return null;
        }
    }

    public IEnumerable<DeviceType> RegisteredDeviceTypes => [DeviceType.Mount];

    // Reads serial-probe matches from ISerialProbeService, so must run after the serial probe pass.
    public bool ConsumesSerialProbe => true;

    public IEnumerable<OnStepDevice> RegisteredDevices(DeviceType deviceType)
    {
        if (_cachedDevices != null && _cachedDevices.TryGetValue(deviceType, out var devices))
        {
            return devices;
        }
        return [];
    }

    // OnStep and OnStepX both report product names beginning with "On-Step" or "OnStep".
    // OnStepX (the active fork hjd1964/OnStepX) typically returns "On-Step" via :GVP#.
    [GeneratedRegex("^On[-]?Step", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GenSupportedProductsRegex();

    /// <summary>
    /// Probes a WiFi candidate (IP from mDNS) on TCP and registers it if it responds
    /// with an OnStep product name. Uses the shared <see cref="TryGetMountInfo"/> probe
    /// (same as the serial path) so the UUID-in-site-slot trick applies: the deviceId
    /// stays stable across DHCP-induced IP changes and across USB ↔ WiFi switches
    /// (the UUID lives in the mount's own memory, independent of transport).
    /// </summary>
    internal async Task QueryWifiHostAsync(Dictionary<DeviceType, List<OnStepDevice>> devices, string instanceName, string ipAddr, int tcpPort, CancellationToken cancellationToken)
    {
        using var probeScope = logger.BeginScope(new Dictionary<string, object>
        {
            ["Transport"] = "TCP",
            ["Host"] = $"{ipAddr}:{tcpPort}",
            ["Source"] = "OnStep",
        });

        using var deadline = timeProvider.CancelAfter(TcpProbeTimeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);

        ISerialConnection conn;
        try
        {
            conn = await TcpSerialConnection.CreateAsync(ipAddr, tcpPort, Encoding.ASCII, timeProvider, logger, cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "OnStep TCP connect failed to {Host}:{Port}", ipAddr, tcpPort);
            return;
        }

        try
        {
            var (productName, productNumber, _, uuid) = await TryGetMountInfo(conn, cts.Token);

            if (productName is null || productNumber is null || !SupportedProductsRegex.IsMatch(productName))
            {
                return;
            }

            var deviceList = devices.TryGetValue(DeviceType.Mount, out var existing) ? existing : (devices[DeviceType.Mount] = []);

            // The mount-resident UUID (the same id as the serial path), else the host it answered on.
            var deviceId = Lx200DeviceId.Of(productName, uuid, ipAddr);

            var displayName = instanceName.Length > 0
                ? $"{productName} ({productNumber}) [{instanceName} @ {ipAddr}]"
                : $"{productName} ({productNumber}) [WiFi @ {ipAddr}]";

            var device = new OnStepDevice(DeviceType.Mount, deviceId, displayName, ipAddr, tcpPort);
            deviceList.Add(new OnStepDevice(device.DeviceUri.WithQueryValues((DeviceQueryKey.Firmware.Key, productNumber))));

            logger.LogDebug("Discovered OnStep WiFi mount: {Name} at {Ip}:{Port} (uuid={Uuid})", displayName, ipAddr, tcpPort, uuid ?? "<none>");
        }
        finally
        {
            await conn.TryCloseAsync();
        }
    }

    /// <summary>
    /// Sends a DNS PTR query for <c>_telescope._tcp.local</c> and collects A-record
    /// responses. Returns (instance-name, ipAddr) pairs. Adapted from the Canon
    /// mDNS scanner: same wire format, different service name.
    /// </summary>
    private static async Task<IReadOnlyList<(string InstanceName, string IpAddr)>> ScanTelescopeMdnsAsync(TimeSpan timeout, ITimeProvider timeProvider, CancellationToken ct)
    {
        using var udp = new UdpClient();
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try
        {
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
            udp.JoinMulticastGroup(MdnsMulticast);
        }
        catch (SocketException)
        {
            // mDNS port already in use (Bonjour/Avahi running); fall back to ephemeral port.
            // The query still goes out, but multicast responses won't reach us. Return empty.
            return [];
        }

        await udp.SendAsync(TelescopeMdnsQuery, new IPEndPoint(MdnsMulticast, MdnsPort), ct);

        using var window = timeProvider.CancelAfter(timeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, window.Token);

        var answers = new TelescopeAnswers();
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                answers.Take((await udp.ReceiveAsync(cts.Token)).Buffer);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: collection window elapsed
        }

        return answers.Found;
    }

    /// <summary>
    /// The hosts that answered a search, those that say they are a telescope first. Whatever else is announced on the shared mDNS port
    /// meanwhile is kept behind them, as a mount need not name the service in the packet that has its address. Each kind is kept up to the
    /// limit, so a busy network takes no place from a mount that names it.
    /// </summary>
    internal sealed class TelescopeAnswers
    {
        private readonly Dictionary<string, string> _telescopes = new Dictionary<string, string>();
        private readonly HashSet<string> _others = new HashSet<string>();

        /// <summary>The hosts to ask, <see cref="MdnsPacket.MostFound"/> in all.</summary>
        public IReadOnlyList<(string InstanceName, string IpAddr)> Found =>
        [
            .. _telescopes.Select(static host => (host.Value, host.Key))
                .Concat(_others.Where(host => !_telescopes.ContainsKey(host)).Select(static host => ("", host)))
                .Take(MdnsPacket.MostFound),
        ];

        public void Take(byte[] packet)
        {
            if (ParseMdnsResponse(packet) is not var (instanceName, ipAddr))
            {
                return;
            }
            if (instanceName is null)
            {
                if (_others.Count < MdnsPacket.MostFound)
                {
                    _others.Add(ipAddr);
                }
            }
            else if (_telescopes.Count < MdnsPacket.MostFound)
            {
                _telescopes.TryAdd(ipAddr, instanceName);
            }
        }
    }

    /// <summary>
    /// The address in a DNS response packet, with the instance name of the telescope it answers for; null for a packet with none, and for
    /// the name where it is no answer to <c>_telescope._tcp.local</c>.
    /// </summary>
    private static (string? InstanceName, string IpAddr)? ParseMdnsResponse(byte[] data)
    {
        if (data.Length < 12)
        {
            return null;
        }

        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        var additionalCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(10));
        var totalRecords = answerCount + BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8)) + additionalCount;

        var offset = 12;
        var questionCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        for (var i = 0; i < questionCount && offset < data.Length; i++)
        {
            MdnsPacket.SkipName(data, ref offset);
            offset += 4; // QTYPE + QCLASS
        }

        string? instanceName = null;
        string? ipAddr = null;

        for (var i = 0; i < totalRecords && offset < data.Length; i++)
        {
            MdnsPacket.SkipName(data, ref offset);
            if (offset + 10 > data.Length)
            {
                break;
            }

            var rType = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            offset += 8; // TYPE(2) + CLASS(2) + TTL(4)
            var rdLength = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            offset += 2;

            if (offset + rdLength > data.Length)
            {
                break;
            }

            switch (rType)
            {
                case 12: // PTR; instance name
                {
                    var nameOffset = offset;
                    var name = MdnsPacket.ReadName(data, ref nameOffset);
                    var suffixIdx = name.IndexOf("._telescope._tcp.local", StringComparison.OrdinalIgnoreCase);
                    if (suffixIdx > 0)
                    {
                        instanceName = name[..suffixIdx];
                    }
                    break;
                }

                case 1 when rdLength == 4: // A. IPv4
                {
                    ipAddr = new IPAddress(data.AsSpan(offset, 4)).ToString();
                    break;
                }
            }

            offset += rdLength;
        }

        return ipAddr is null ? null : (instanceName, ipAddr);
    }
}

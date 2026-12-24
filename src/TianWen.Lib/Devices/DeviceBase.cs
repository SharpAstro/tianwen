using Microsoft.Extensions.Logging;
using System;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices;

public abstract record class DeviceBase(Uri DeviceUri)
{
    private DeviceType? _deviceType;

    [JsonIgnore]
    public DeviceType DeviceType => _deviceType ??= DeviceTypeOf(DeviceUri);

    private string? _deviceId;

    /// <summary>
    /// The path of the device URI alone, no scheme or host: a NAME for the device's files and secrets (the credential
    /// store, <c>Profiles/BacklashHistory/&lt;id&gt;.json</c>, profile lookup). To ask whether two URIs name the same
    /// device, use <see cref="DeviceUriExtensions.DeviceKey"/> or <see cref="SameDevice"/>, never this.
    /// </summary>
    [JsonIgnore]
    public string DeviceId => _deviceId ??= DeviceIdOf(DeviceUri);

    private NameValueCollection? _query;
    [JsonIgnore]
    public NameValueCollection Query => _query ??= HttpUtility.ParseQueryString(DeviceUri.Query);

    [JsonIgnore]
    public string DisplayName => DisplayNameOf(DeviceUri);

    [JsonIgnore]
    public string DeviceClass => DeviceClassOf(DeviceUri);

    // The ONE reading of a device URI. The instance properties above call these, and so does
    // anything that has a URI but no device (Profile.Detailed describing an undiscovered device),
    // so the two can never disagree about what a URI says.

    /// <summary>The device type is the URI scheme.</summary>
    internal static DeviceType DeviceTypeOf(Uri deviceUri) => DeviceTypeHelper.TryParseDeviceType(deviceUri.Scheme);

    /// <summary>The device id is the path segments after the leading slash, joined.</summary>
    internal static string DeviceIdOf(Uri deviceUri) => string.Concat(deviceUri.Segments[1..]);

    /// <summary>
    /// The display name is the URL-decoded fragment. Public so a client can name a device from its URI alone, as a rig's
    /// view names its OTAs' devices from the rig's profile (P5b part 9), with no hub to ask.
    /// </summary>
    public static string DisplayNameOf(Uri deviceUri) => HttpUtility.UrlDecode(deviceUri.Fragment.TrimStart('#'));

    /// <summary>The device class is the URI host.</summary>
    internal static string DeviceClassOf(Uri deviceUri) => deviceUri.Host;

    /// <summary>
    /// Short vendor / transport moniker shown in the equipment device list
    /// (e.g. "ASCOM", "ZWO", "Canon", "OnStep"). Default strips the conventional
    /// "Device" suffix from the type name; override in subclasses where case
    /// or aliasing matters ("Ascom" -> "ASCOM", "IOptron" -> "iOptron", etc.).
    /// </summary>
    [JsonIgnore]
    public virtual string Source
    {
        get
        {
            var typeName = GetType().Name;
            return typeName switch
            {
                "AscomDevice" => "ASCOM",
                "IOptronDevice" => "iOptron",
                "OpenPHD2GuiderDevice" => "PHD2",
                "BuiltInGuiderDevice" => "Built-in",
                "ManualFilterWheelDevice" => "Manual",
                "ManualCoverDevice" => "Manual",
                "OpenMeteoDevice" => "Open-Meteo",
                "OpenWeatherMapDevice" => "OpenWeather",
                "NoneDevice" => "",
                _ => typeName.EndsWith("Device", StringComparison.Ordinal)
                    ? typeName[..^"Device".Length]
                    : typeName,
            };
        }
    }

    /// <summary>
    /// Configurable settings for this device, described as URI query parameter descriptors.
    /// The equipment tab iterates these to render a generic settings pane.
    /// Override in subclasses to declare device-specific settings.
    /// </summary>
    [JsonIgnore]
    public virtual ImmutableArray<DeviceSettingDescriptor> Settings => [];

    /// <summary>
    /// Whether <paramref name="usb"/>, a USB device of this computer, can be this one by its maker's ids (#1745,
    /// <see cref="Usb.UsbDeviceMatch"/>). For a device that its maker's SDK drives: no SDK says which USB device its camera is. False
    /// by default, which is right for one on the network, for an ASCOM driver, and for one with a serial port, which is found by the port.
    /// </summary>
    internal virtual bool CanBeUsbDevice(SharpAstro.Usb.UsbDevice usb) => false;

    protected virtual string? CustomToString() => null;

    public sealed override string ToString()
    {
        if (CustomToString() is { } custom)
        {
            return custom;
        }

        var stringBuilder = new StringBuilder();
        var deviceTypeName = DeviceType.PascalCaseStringToName();

        stringBuilder.AppendFormat("[{0} {1}]", 
            GetType().Name.Replace(deviceTypeName, "").PascalCaseStringToName().Replace(" Device", ""),
            deviceTypeName
        );

        if (!string.IsNullOrWhiteSpace(DisplayName))
        {
            stringBuilder.AppendFormat(" {0}", DisplayName);
        }

        stringBuilder.AppendFormat(" ({0})", DeviceId);

        return stringBuilder.ToString();
    }

    public virtual bool TryInstantiateDriver<TDeviceDriver>(IServiceProvider sp, [NotNullWhen(true)] out TDeviceDriver? driver)
        where TDeviceDriver : IDeviceDriver
    {
        if (NewInstanceFromDevice(sp) is TDeviceDriver asT)
        {
            driver = asT;
            return true;
        }
        else
        {
            driver = default;
            return false;
        }
    }

    protected virtual IDeviceDriver? NewInstanceFromDevice(IServiceProvider sp) => null;

    /// <summary>
    /// The serial port to open for this device, or null when its URI names none: the port that has its port's own key now, else the
    /// one the URI names (<see cref="Discovery.StoredSerialPort"/>). Every <see cref="ConnectSerialDeviceAsync"/> opens what this
    /// answers, never the URI's port as it stands: on Linux that name can be another device's by now (#784).
    /// </summary>
    /// <exception cref="Discovery.SerialPortTakenException">The device is not plugged in where it was found, and the port its URI
    /// names is another device's now.</exception>
    protected string? SerialPortToOpen(IExternal external, ILogger logger)
    {
        if (Query.QueryValue(DeviceQueryKey.Port) is not { Length: > 0 } stored)
        {
            return null;
        }

        var port = Discovery.StoredSerialPort.ToOpen(DeviceUri, DisplayName, stored, external.ListSerialPorts());
        if (!Discovery.StoredSerialPort.IsSamePort(port, stored))
        {
            logger.LogInformation("{Device} is on {Port} now, not on {StoredPort}: found by its port's own key, and opened there.",
                DisplayName, port, stored);
        }

        return port;
    }

    public virtual async ValueTask<ISerialConnection?> ConnectSerialDeviceAsync(IExternal external, ILogger logger, ITimeProvider timeProvider, int baud = 9600, Encoding? encoding = null, CancellationToken cancellationToken = default)
    {
        if (SerialPortToOpen(external, logger) is { } port)
        {
            var selectedBaud = int.TryParse(Query.QueryValue(DeviceQueryKey.Baud), CultureInfo.InvariantCulture, out var customBaud) ? customBaud : baud;

            if (port.StartsWith(ISerialConnection.SerialProto, StringComparison.Ordinal)
                || port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || port.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)[^1].StartsWith("tty", StringComparison.Ordinal)
            )
            {
                return await external.OpenSerialDeviceAsync(port, selectedBaud, encoding ?? Encoding.ASCII, cancellationToken: cancellationToken);
            }
        }

        return null;
    }

    /// <summary>
    /// Compares two device URIs by identity, their <see cref="DeviceUriExtensions.DeviceKey"/> (scheme + authority +
    /// path), ignoring query parameters and fragment, case-insensitively as the hub's maps do. Query params carry
    /// runtime config (e.g. site coordinates on a mount URI) that should not affect device identity.
    /// </summary>
    /// <remarks>
    /// Both <see cref="NotNullWhenAttribute"/>s state what the body decides: a true answer means
    /// neither side was null, which is what lets a caller read the URI it just compared without a
    /// null-forgiving <c>!</c>.
    /// </remarks>
    public static bool SameDevice([NotNullWhen(true)] Uri? a, [NotNullWhen(true)] Uri? b) =>
        a is not null && b is not null
        && DeviceUriExtensions.DeviceKeyComparer.Equals(a.DeviceKey, b.DeviceKey);

    internal static bool IsValidHost(string host) => Uri.CheckHostName(host) switch
    {
        UriHostNameType.Dns or
        UriHostNameType.IPv4 or
        UriHostNameType.IPv6 => true,
        _ => false
    };
}
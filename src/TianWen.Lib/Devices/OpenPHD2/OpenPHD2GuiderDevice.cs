using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using TianWen.Lib;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.Guider;

namespace TianWen.Lib.Devices.OpenPHD2;

public record class OpenPHD2GuiderDevice(Uri DeviceUri) : GuiderDeviceBase(DeviceUri)
{
    private (string Host, uint InstanceId, string? ProfileName)? _parsedDeviceId;

    public OpenPHD2GuiderDevice(DeviceType deviceType, string deviceId, string displayName)
        : this(new Uri($"{deviceType}://{typeof(OpenPHD2GuiderDevice).Name}/{deviceId}#{displayName}"))
    {
    }

    internal static (string Host, uint InstanceId) ParseEndpoint(IPEndPoint host)
    {
        var instanceId = host.Port - 4400 + 1;
        return (host.Address.ToString(), instanceId > 0 ? (uint)instanceId : 1);
    }

    /// <summary>
    /// The profile's name goes into the address as its last part. What would end that part early or read as an escape there is escaped here ("Rig #2" was cut
    /// to "Rig", and so was "Rig #3"); everything else is left to <see cref="Uri"/>, so the addresses in saved profiles stay what they are.
    /// </summary>
    internal static string MakeDeviceId(string host, uint instance, string? profileName = null) => profileName is { Length: > 0 }
        ? $"{host}/{instance}/{profileName.Trim().Replace("%", "%25").Replace("#", "%23").Replace("?", "%3F")}"
        : $"{host}/{instance}";

    internal static (string Host, uint InstanceId, string? ProfileName) ParseDeviceId(string deviceId)
    {
        var deviceIdSplit = deviceId.Split('/', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (deviceIdSplit.Length < 2 || !IsValidHost(deviceIdSplit[0]))
        {
            throw new ArgumentException($"Could not parse hostname in {deviceId}", nameof(deviceId));
        }

        if (!uint.TryParse(deviceIdSplit[1], out uint instanceId))
        {
            throw new ArgumentException($"Could not parse instance id in {deviceId}", nameof(deviceId));
        }

        var host = deviceIdSplit[0];

        // The id is the address's path, where a space is "%20": the name is the one PHD2 knows its profile by.
        if (deviceIdSplit.Length is 3 && Uri.UnescapeDataString(deviceIdSplit[2]) is var profileName && !string.IsNullOrWhiteSpace(profileName))
        {
            return (host, instanceId, profileName.Trim());
        }
        else
        {
            return (host, instanceId, null);
        }
    }

    internal OpenPHD2GuiderDevice WithProfile(string profileName)
    {
        var (host, instance, _) = _parsedDeviceId ??= ParseDeviceId(DeviceId);

        return new OpenPHD2GuiderDevice(DeviceType, MakeDeviceId(host, instance, profileName), profileName);
    }


    [JsonIgnore]
    public string Host => (_parsedDeviceId ??= ParseDeviceId(DeviceId)).Host;

    [JsonIgnore]
    public uint InstanceId => (_parsedDeviceId ??= ParseDeviceId(DeviceId)).InstanceId;

    [JsonIgnore]
    public override string? ProfileName => (_parsedDeviceId ??= ParseDeviceId(DeviceId)).ProfileName;

    protected override IDeviceDriver? NewInstanceFromDevice(IServiceProvider sp) => DeviceType switch
    {
        DeviceType.Guider => new OpenPHD2GuiderDriver(this, sp.GetRequiredService<IExternal>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(OpenPHD2GuiderDriver)), sp.GetRequiredService<ITimeProvider>()),
        _ => null
    };
}
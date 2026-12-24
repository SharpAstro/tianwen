using System;
using System.Collections.Generic;
using System.Web;
using SharpAstro.Serial;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.Discovery;

/// <summary>
/// Finds the serial port a stored device is on NOW (#784). Its URI names the port a discovery last found it on, and by now that
/// name can be another device's: Linux gives <c>ttyUSB0</c>, <c>ttyUSB1</c> out in the order devices are plugged in, so two
/// focusers put back into their own sockets the other way round have swapped names, and a device that drops off the bus while
/// its port is open comes back under a new one. The URI also notes the port's own key (<see cref="DeviceQueryKey.PortKey"/>:
/// the USB bridge's serial, or the USB socket), and the port that has that key is the device's, whatever it is called.
/// </summary>
/// <remarks>
/// What is opened, by what the device's id ends in and where its key is among the ports listed now:
/// <list type="table">
///   <listheader><term>The id</term><description>one port has the key / none has it</description></listheader>
///   <item><term>names the hardware itself (an OnStep UUID)</term><description>that port / the stored name</description></item>
///   <item><term>ends in the key (<c>GeminiFocuser_socket-1a2b3c4d</c>)</term><description>that port / the stored name, refused
///   where that is a Linux name another device has now</description></item>
///   <item><term>ends in the port's name (no key, or one two ports shared)</term><description>the stored name either way</description></item>
/// </list>
/// Where several ports have the key, the stored name decides if it is one of them; if it is not, it is as if none had it.
/// A port a person typed (<see cref="DeviceQueryKey.PortTyped"/>) is opened as typed, whatever has the key.
/// </remarks>
internal static class StoredSerialPort
{
    /// <summary>
    /// The listed port that has the key <paramref name="deviceUri"/> was found with. Null when none has it, when the URI has no key
    /// that names the device or a port a person typed, and when several have it and the port the URI names is not one of them.
    /// </summary>
    public static string? ByItsKey(Uri deviceUri, IReadOnlyList<ListedSerialPort> listed)
        => KeyOf(deviceUri) is { } known ? Having(known.Key, deviceUri.QueryValue(DeviceQueryKey.Port), listed).Port : null;

    /// <summary>
    /// The port <paramref name="deviceUri"/> is on now, as a connect finds it. Null where a connect is refused (<see cref="ToOpen"/>): the
    /// device is on none of them, and whatever has <paramref name="storedPort"/> open is another one.
    /// </summary>
    public static string? PortNow(Uri deviceUri, string storedPort, IReadOnlyList<ListedSerialPort> listed) => Find(deviceUri, storedPort, listed).Port;

    /// <summary>The port to open for <paramref name="deviceUri"/>: the one that has its key now, else <paramref name="storedPort"/>, the one it names.</summary>
    /// <param name="deviceUri">The stored device.</param>
    /// <param name="displayName">What the user knows it as, for the refusal.</param>
    /// <param name="storedPort">The port its URI names.</param>
    /// <param name="listed">Every port there is now, the ones in use included.</param>
    /// <exception cref="SerialPortTakenException">
    /// The key is all that names the device, no port has it, and the name it had is another device's now. Opening that one would drive
    /// the wrong one of two identical focusers, with nothing on the wire to tell. Only for a Linux name: a Windows COM number stays
    /// with its socket or its bridge's serial (#783), so there the stored name is still the device's.
    /// </exception>
    public static string ToOpen(Uri deviceUri, string displayName, string storedPort, IReadOnlyList<ListedSerialPort> listed)
    {
        var (port, kind, several) = Find(deviceUri, storedPort, listed);
        if (port is not null)
        {
            return port;
        }

        var bare = ISerialConnection.CleanupPortName(storedPort);
        throw new SerialPortTakenException(bare, (kind, several) switch
        {
            (_, true) => $"{displayName} was not opened: {bare} is another device now, and more than one port has its key. Run Discover and choose it again.",
            ("device", _) => $"{displayName} is not plugged in, and {bare} is another device now. Plug it in, or run Discover if it has another cable.",
            _ => $"{displayName} is not in the USB socket it was found in, and {bare} is another device now. Plug it back in there, or run Discover to find it.",
        });
    }

    /// <summary>
    /// Where <paramref name="deviceUri"/> is now. No port is a refusal, and then <c>Kind</c> is what its key is of and <c>Several</c> tells
    /// more than one port with that key from none.
    /// </summary>
    private static (string? Port, string? Kind, bool Several) Find(Uri deviceUri, string storedPort, IReadOnlyList<ListedSerialPort> listed)
    {
        // The stored name as the list spells it: a port typed as "COM9" and opened as that would not be known as in use, and a
        // discovery would probe it.
        ListedSerialPort? hasTheName = null;
        foreach (var port in listed)
        {
            if (IsSamePort(storedPort, port.Port))
            {
                hasTheName = port;
            }
        }

        var name = hasTheName?.Port ?? storedPort;
        if (KeyOf(deviceUri) is not { } known)
        {
            return (name, null, false);
        }

        var (hasTheKey, several) = Having(known.Key, storedPort, listed);
        if (hasTheKey is not null)
        {
            return (hasTheKey, known.Kind, several);
        }

        // A port with nothing but its name does not say which device is on it, so the stored name is still the best there is.
        var isAnotherDevice = known.EndsTheId && SerialPortNames.FollowsPlugOrder(storedPort) && hasTheName is { Identity.Kind: not SerialIdentityKind.PortName };
        return (isAnotherDevice ? null : name, known.Kind, several);
    }

    /// <summary>
    /// <paramref name="deviceUri"/> naming <paramref name="port"/>, in its query and at the end of its display name, where a probe
    /// writes the port for people (<c>Gemini Focuser Pro on /dev/ttyUSB0</c>): two focusers that swapped names must not go on
    /// showing each other's.
    /// </summary>
    public static Uri OnPort(Uri deviceUri, string port)
    {
        var uri = deviceUri.WithQueryValues((DeviceQueryKey.Port.Key, port));
        var name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        var on = name.LastIndexOf(" on ", StringComparison.Ordinal);
        return on > 0 && SerialPortNames.TryNormalize(name[(on + 4)..], out _)
            ? new UriBuilder(uri) { Fragment = $"{name[..on]} on {ISerialConnection.RemoveProtoPrrefix(port)}" }.Uri
            : uri;
    }

    /// <summary>Whether two port names, each with or without <c>serial:</c> and <c>/dev/</c>, are one port.</summary>
    public static bool IsSamePort(string? a, string? b)
        => a is { Length: > 0 } && b is { Length: > 0 }
            && string.Equals(ISerialConnection.CleanupPortName(a), ISerialConnection.CleanupPortName(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The one port that has <paramref name="key"/>, or <paramref name="storedPort"/> when it is among several that have it. Without a
    /// port, <c>Several</c> tells more than one from none.
    /// </summary>
    private static (string? Port, bool Several) Having(string key, string? storedPort, IReadOnlyList<ListedSerialPort> listed)
    {
        string? found = null;
        var several = false;
        foreach (var (port, identity) in listed)
        {
            if (!string.Equals(identity.Key, key, StringComparison.Ordinal))
            {
                continue;
            }

            if (IsSamePort(storedPort, port))
            {
                return (port, false);
            }

            several |= found is not null;
            found = port;
        }

        return several ? (null, true) : (found, false);
    }

    /// <summary>
    /// The key <paramref name="deviceUri"/> was found with, where it names this device, and whether the id ends in it. Null for a port
    /// that had only its name, and for one a person typed. Null too for an id that ends in the port's NAME with a key noted beside it:
    /// two ports reported that key then (clone adapters ship one serial, <see cref="SerialPortIdentity.SharedWithAnotherPort"/>), so the
    /// one that has it now may be the other unit.
    /// </summary>
    private static (string Key, string Kind, bool EndsTheId)? KeyOf(Uri deviceUri)
    {
        var query = HttpUtility.ParseQueryString(deviceUri.Query);
        if (bool.TryParse(query.QueryValue(DeviceQueryKey.PortTyped), out var typed) && typed)
        {
            return null;
        }

        if (query.QueryValue(DeviceQueryKey.PortKey) is not { } key
            || query.QueryValue(DeviceQueryKey.PortIdentity) is not { } kind
            || SerialPortIdentity.IdSuffixOf(kind, key) is not { } ending)
        {
            return null;
        }

        return Uri.UnescapeDataString(deviceUri.DeviceKey).EndsWith($"_{ending}", StringComparison.OrdinalIgnoreCase) ? (key, kind, EndsTheId: true)
            : deviceUri.ModelKey is null ? (key, kind, EndsTheId: false)
            : null;
    }
}

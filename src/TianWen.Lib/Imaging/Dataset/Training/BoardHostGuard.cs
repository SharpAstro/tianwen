using System;
using System.Net;

namespace TianWen.Lib.Imaging.Dataset.Training;

/// <summary>
/// Which <c>Host</c> header the training board answers (#2853). A page in the owner's browser can reach a loopback
/// listener by DNS rebinding (its name resolves to 127.0.0.1 after the page loaded), and then reads whatever the board
/// serves; the browser still sends the attacker's name as the Host, so a board that answers only the names it is meant
/// to be reached by is closed to it.
/// </summary>
public static class BoardHostGuard
{
    /// <summary>
    /// True when <paramref name="hostHeader"/> (with or without a port) names this board: <c>localhost</c> and loopback
    /// addresses always; under <paramref name="lan"/> also any IP literal and <paramref name="machineName"/>.
    /// </summary>
    public static bool Allows(string? hostHeader, bool lan, string machineName)
    {
        if (!TryHostOf(hostHeader, out var host))
        {
            return false;
        }
        if (IPAddress.TryParse(host, out var address))
        {
            return lan || IPAddress.IsLoopback(address);
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return lan && machineName.Length > 0 && host.Equals(machineName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryHostOf(string? header, out string host)
    {
        host = "";
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }
        var text = header.Trim();
        if (text[0] == '[')
        {
            var close = text.IndexOf(']');
            if (close < 0)
            {
                return false;
            }
            host = text[1..close];
            var after = text[(close + 1)..];
            return after.Length == 0 || (after[0] == ':' && IsPort(after.AsSpan(1)));
        }
        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            if (!IsPort(text.AsSpan(colon + 1)))
            {
                return false;
            }
            text = text[..colon];
        }
        host = text.TrimEnd('.');
        return host.Length > 0;
    }

    private static bool IsPort(ReadOnlySpan<char> port) => port.Length is > 0 and <= 5 && int.TryParse(port, out var p) && p is > 0 and < 65536;
}

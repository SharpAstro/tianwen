using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Devices.OpenPHD2;

/// <summary>
/// The file PHD2 makes for its <c>save_image</c> call, and whether this computer is the one that made it.
/// </summary>
/// <remarks>
/// PHD2's source (<c>event_server.cpp</c>, <c>save_image</c>): the file is <c>wxFileName::CreateTempFileName</c> of
/// <c>MyFrame::GetDefaultFileDir()</c> + <c>save_image_</c>, the folder being wxWidgets' local data folder of the application
/// <c>phd2</c> (<c>PHD2</c> on macOS). wxWidgets makes the name with <c>GetTempFileName</c> on Windows, which keeps three letters of
/// the prefix (<c>savXXXX.tmp</c>, the number in hex), and with <c>mkstemp</c> elsewhere (<c>save_image_XXXXXX</c>).
/// </remarks>
internal static partial class Phd2SavedImage
{
    /// <summary>The folder of the PHD2 of this account on this computer.</summary>
    public static string DefaultFolder =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "phd2")
        : OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "PHD2")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".phd2");

    /// <summary>Whether <paramref name="host"/>, as a guider's address names it, is this computer.</summary>
    public static bool IsThisComputer(string host)
    {
        var bare = host.TrimEnd('.');
        if (string.Equals(bare, "localhost", StringComparison.OrdinalIgnoreCase)
            || ThisComputerName.IsNamed(bare, [Environment.MachineName, Dns.GetHostName()], ThisComputerName.Suffixes()))
        {
            return true;
        }
        if (!IPAddress.TryParse(host, out var address))
        {
            return false;
        }
        return IPAddress.IsLoopback(address)
            || NetworkInterface.GetAllNetworkInterfaces()
                .Any(network => network.GetIPProperties().UnicastAddresses.Any(own => own.Address.Equals(address)));
    }

    /// <summary>
    /// The full path of <paramref name="named"/> where it is a file PHD2 makes for <c>save_image</c> in <paramref name="folder"/>: a
    /// local absolute path (no share, no device name), in that folder, with PHD2's name for it, and no link. Null otherwise.
    /// </summary>
    public static string? TryResolve(string named, string folder)
    {
        // A share and a device name both start with two separators.
        if (!Path.IsPathFullyQualified(named) || named.StartsWith(@"\\", StringComparison.Ordinal) || named.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }
        var full = Path.GetFullPath(named);
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (Path.GetDirectoryName(full) is not { } parent
            || !string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), comparison))
        {
            return null;
        }
        var name = Path.GetFileName(full);
        if (!(OperatingSystem.IsWindows() ? WindowsName().IsMatch(name) : UnixName().IsMatch(name)))
        {
            return null;
        }
        var file = new FileInfo(full);
        return file.Exists && file.LinkTarget is null && (file.Attributes & FileAttributes.ReparsePoint) == 0 ? full : null;
    }

    [GeneratedRegex(@"\Asav[0-9a-f]{1,4}\.tmp\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsName();

    [GeneratedRegex(@"\Asave_image_[0-9A-Za-z]{6}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UnixName();
}

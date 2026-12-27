using System;
using System.IO;

namespace TianWen.Lib.Devices;

/// <summary>
/// The file a device has in a folder of its kind, a mount's last position or a focuser's backlash history, named by the
/// device's <see cref="DeviceBase.DeviceId"/>.
/// </summary>
internal static class DeviceFile
{
    /// <summary>
    /// The path of <paramref name="deviceId"/>'s file in <paramref name="folder"/>. The id is what the device's URI says, so
    /// it goes into the name as a file name only (<see cref="IExternal.GetSafeFileName"/>). An id that ends in the path of its
    /// port (<c>GeminiFocuser_/dev/ttyUSB0</c>) used to name a file in folders below this one: what was kept there takes its
    /// place here the first time it is asked for.
    /// </summary>
    public static string PathFor(IExternal external, DirectoryInfo folder, string deviceId, string extension)
    {
        var root = Path.TrimEndingDirectorySeparator(folder.FullName) + Path.DirectorySeparatorChar;
        var path = root + external.GetSafeFileName(deviceId + extension);
        var below = Path.GetFullPath(deviceId + extension, root);
        if (below.StartsWith(root, StringComparison.Ordinal) && below != path && !File.Exists(path) && File.Exists(below))
        {
            try
            {
                File.Move(below, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another process has just moved it, or has it open: the device has no file this once.
            }
        }
        return path;
    }
}

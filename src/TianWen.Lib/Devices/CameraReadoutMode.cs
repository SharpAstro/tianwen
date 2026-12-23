using System;
using System.Collections.Generic;

namespace TianWen.Lib.Devices;

/// <summary>A camera's readout mode by its name, whatever the name's case: one rule for every driver that has several.</summary>
internal static class CameraReadoutMode
{
    /// <summary>The place of the mode named <paramref name="name"/> in <paramref name="modes"/>; -1 where there is none of that name.</summary>
    public static int IndexOf(IReadOnlyList<string> modes, string name)
    {
        for (var i = 0; i < modes.Count; i++)
        {
            if (string.Equals(modes[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// As <see cref="IndexOf"/>, and a mode the camera does not have is refused, never passed over: darks taken in another mode than the one asked for
    /// fit no lights.
    /// </summary>
    public static int Find(IReadOnlyList<string> modes, string name)
        => IndexOf(modes, name) is >= 0 and var index ? index
            : throw new ArgumentOutOfRangeException(nameof(name), name,
                modes.Count > 0 ? $"Readout mode must be one of {string.Join(", ", modes)}" : "This camera has a single readout mode");
}

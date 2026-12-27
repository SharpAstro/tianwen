using System;
using System.Text;

namespace TianWen.Lib.Connections;

/// <summary>
/// The names in an mDNS packet. Anybody on the network may send one, so it is read as far as it goes and never past its end:
/// a packet that is cut short, or makes no sense, is no device and ends no search.
/// </summary>
internal static class MdnsPacket
{
    /// <summary>The most devices that one search of the network goes on to ask, as it asks one after the other.</summary>
    public const int MostFound = 64;

    /// <summary>
    /// The name at <paramref name="offset"/>, which moves past it. A name's labels and the pointers in it (the rest of a name
    /// can stand elsewhere in the packet) are followed ten times in all, so one that points at itself ends too.
    /// </summary>
    public static string ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        var name = new StringBuilder(64);
        int? after = null;
        for (var parts = 0; parts < 10 && offset < packet.Length; parts++)
        {
            var length = packet[offset];
            if (length == 0)
            {
                offset++;
                break;
            }

            // A pointer: the top two bits, and the place in the fourteen after them.
            if ((length & 0xC0) == 0xC0)
            {
                after ??= offset + 2;
                offset = offset + 1 < packet.Length ? ((length & 0x3F) << 8) | packet[offset + 1] : packet.Length;
                continue;
            }

            offset++;
            if (name.Length > 0)
            {
                name.Append('.');
            }
            name.Append(Encoding.ASCII.GetString(packet[offset..Math.Min(offset + length, packet.Length)]));
            offset += length;
        }

        offset = after ?? offset;
        return name.ToString();
    }

    /// <summary>Moves <paramref name="offset"/> past the name that stands there.</summary>
    public static void SkipName(ReadOnlySpan<byte> packet, ref int offset)
    {
        while (offset < packet.Length)
        {
            var length = packet[offset];
            if (length == 0)
            {
                offset++;
                break;
            }
            if ((length & 0xC0) == 0xC0)
            {
                offset += 2;
                break;
            }
            offset += 1 + length;
        }
    }
}

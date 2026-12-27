using Shouldly;
using TianWen.Lib.Connections;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The names in an mDNS packet, as anybody on the network may send it.</summary>
public class MdnsPacketTests
{
    // "local" at 0, "_tcp" and a pointer to it at 7, and a name that is a pointer to that one at 14.
    private static readonly byte[] Packet = [5, .. "local"u8, 0, 4, .. "_tcp"u8, 0xC0, 0, 0xC0, 7, 9];

    [Theory]
    [InlineData(0, "local", 7)]
    [InlineData(7, "_tcp.local", 14)]
    [InlineData(14, "_tcp.local", 16)]
    public void ANameIsReadWithWhatItPointsTo(int offset, string name, int after)
    {
        var skipped = offset;

        MdnsPacket.ReadName(Packet, ref offset).ShouldBe(name);
        MdnsPacket.SkipName(Packet, ref skipped);

        (offset, skipped).ShouldBe((after, after));
    }

    [Fact]
    public void ANameThatEndsWithThePacketOrPointsNowhereIsReadAsFarAsItGoes()
    {
        static string Read(params byte[] packet)
        {
            var offset = 0;
            var name = MdnsPacket.ReadName(packet, ref offset);
            offset.ShouldBeGreaterThan(0);
            return name;
        }

        Read(5, (byte)'l', (byte)'o').ShouldBe("lo");
        Read(3, (byte)'a', (byte)'b', (byte)'c').ShouldBe("abc");
        Read(0xC0).ShouldBeEmpty();
        Read(0xFF, 0xFF).ShouldBeEmpty();
        // One that points at itself, and one that goes round.
        Read(0xC0, 0).ShouldBeEmpty();
        Read(1, (byte)'a', 0xC0, 0).ShouldBe("a.a.a.a.a");
    }
}

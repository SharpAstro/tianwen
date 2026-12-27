using Shouldly;
using System.Linq;
using TianWen.Lib.Connections;
using TianWen.Lib.Devices.OnStep;
using Xunit;
using static TianWen.Lib.Tests.CanonDiscoveryTests;

namespace TianWen.Lib.Tests;

/// <summary>What a search for OnStep mounts takes from the shared mDNS port, where every device of a network announces itself.</summary>
public class OnStepSearchTests
{
    private const string Service = "_telescope._tcp.local";

    private static byte[] Telescope(string name, byte last) => MdnsResponse((Service, 12, Name($"{name}.{Service}")), ($"{name}.local", 1, [192, 168, 0, last]));

    private static byte[] Other(byte third, byte last) => MdnsResponse(("printer.local", 1, [10, 0, third, last]));

    [Fact]
    public void TheHostsThatSayTheyAreATelescopeComeFirst()
    {
        var answers = new OnStepDeviceSource.TelescopeAnswers();

        answers.Take(Other(0, 1));
        // A mount need not name the service in the packet that has its address, so this one is kept, and is known once it does.
        answers.Take(MdnsResponse(("onstep.local", 1, [192, 168, 0, 7])));
        answers.Take(Telescope("OnStep", 7));
        answers.Take(Telescope("Again", 7));
        answers.Take([1, 2, 3]);
        answers.Take(MdnsResponse((Service, 12, Name($"NoAddress.{Service}"))));

        answers.Found.ShouldBe([("OnStep", "192.168.0.7"), ("", "10.0.0.1")]);
    }

    [Fact]
    public void ABusyNetworkTakesNoMountsPlace()
    {
        var answers = new OnStepDeviceSource.TelescopeAnswers();

        for (var i = 0; i < 3 * MdnsPacket.MostFound; i++)
        {
            answers.Take(Other((byte)(i / 250), (byte)(i % 250)));
        }
        answers.Take(Telescope("OnStep", 7));

        answers.Found[0].ShouldBe(("OnStep", "192.168.0.7"));
        answers.Found.Count.ShouldBe(1 + MdnsPacket.MostFound);
        answers.Found.Skip(1).ShouldAllBe(static host => host.InstanceName.Length == 0);
    }
}

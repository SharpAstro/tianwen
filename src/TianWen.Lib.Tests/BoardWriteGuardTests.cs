using System.Net;
using Shouldly;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary><see cref="BoardWriteGuard"/>: which requests may write a verdict on the training board.</summary>
public sealed class BoardWriteGuardTests
{
    private static readonly IPAddress Loopback = IPAddress.Loopback;

    [Theory]
    [InlineData("same-origin", "http://localhost:5180", "localhost:5180")]
    [InlineData("none", null, "localhost:5180")]
    [InlineData(null, null, "localhost:5180")]
    [InlineData("", "", "127.0.0.1:5180")]
    [InlineData("same-origin", "http://LOCALHOST:5180", "localhost:5180")]
    [InlineData(null, "http://localhost", "localhost")]
    public void APageOfTheBoardOnThisMachineMayWrite(string? site, string? origin, string? host)
        => BoardWriteGuard.Allows(Loopback, site, origin, host).ShouldBeTrue();

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    [InlineData("Same-Origin")]
    public void APageOfAnotherSiteMayNot(string site)
        => BoardWriteGuard.Allows(Loopback, site, null, "localhost:5180").ShouldBeFalse();

    [Theory]
    [InlineData("http://localhost:5181", "localhost:5180")]
    [InlineData("http://evil.example", "localhost:5180")]
    [InlineData("null", "localhost:5180")]
    [InlineData("http://localhost:5180", null)]
    [InlineData("http://localhost:5180", "")]
    public void AnOriginThatIsNotTheHostsMayNot(string origin, string? host)
        => BoardWriteGuard.Allows(Loopback, null, origin, host).ShouldBeFalse();

    [Fact]
    public void LoopbackInEitherFamilyMayWrite()
    {
        BoardWriteGuard.Allows(IPAddress.IPv6Loopback, null, null, "localhost").ShouldBeTrue();
        BoardWriteGuard.Allows(IPAddress.Parse("127.0.0.2"), null, null, "localhost").ShouldBeTrue();
        BoardWriteGuard.Allows(IPAddress.Parse("::ffff:127.0.0.1"), null, null, "localhost").ShouldBeTrue();
    }

    [Theory]
    [InlineData("192.168.1.5")]
    [InlineData("::ffff:192.168.1.5")]
    [InlineData("fe80::1")]
    public void AMachineOnTheLanMayNot(string remote)
        => BoardWriteGuard.Allows(IPAddress.Parse(remote), "same-origin", "http://192.168.1.5:5180", "192.168.1.5:5180").ShouldBeFalse();

    [Fact]
    public void NoRemoteAddressMayNot() => BoardWriteGuard.Allows(null, null, null, "localhost").ShouldBeFalse();
}

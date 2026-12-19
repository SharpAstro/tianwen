using Shouldly;
using TianWen.Lib.Imaging.Dataset.Training;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary><see cref="BoardHostGuard"/>: the Host headers the training board answers (#2853).</summary>
public sealed class BoardHostGuardTests
{
    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:5180")]
    [InlineData("LOCALHOST:5180")]
    [InlineData("127.0.0.1:5180")]
    [InlineData("127.0.0.2")]
    [InlineData("[::1]:5180")]
    [InlineData("[::1]")]
    public void LoopbackNamesAreAllowedWithOrWithoutLan(string host)
    {
        BoardHostGuard.Allows(host, false, "DE1").ShouldBeTrue();
        BoardHostGuard.Allows(host, true, "DE1").ShouldBeTrue();
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:5180")]
    [InlineData("127.0.0.1.evil.example")]
    [InlineData("DE1")]
    [InlineData("192.168.1.5:5180")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("localhost:notaport")]
    [InlineData("[::1")]
    public void AnythingElseIsRefusedOnLoopback(string? host) => BoardHostGuard.Allows(host, false, "DE1").ShouldBeFalse();

    [Theory]
    [InlineData("192.168.1.5:5180", true)]
    [InlineData("[fe80::1]:5180", true)]
    [InlineData("de1:5180", true)]
    [InlineData("DE1", true)]
    [InlineData("evil.example:5180", false)]
    [InlineData("de1.evil.example", false)]
    [InlineData("", false)]
    public void UnderLanAnIpLiteralAndThisMachinesNameAreAllowed(string host, bool allowed)
        => BoardHostGuard.Allows(host, true, "DE1").ShouldBe(allowed);
}

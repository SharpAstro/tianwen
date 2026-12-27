using Shouldly;
using TianWen.Cli;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// What <c>tianwen node allow</c> takes for a pairing code rather than an address (#2981). A code is looked for first, since
/// an address parser takes six digits for an IPv4 address.
/// </summary>
public class NodeAllowCodeTests
{
    [Theory]
    [InlineData("123456", "123456")]
    [InlineData("123 456", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData("000001", "000001")]
    public void SixDigitsAreACode(string typed, string code) => NodeSubCommand.CodeIn([typed]).ShouldBe(code);

    [Fact]
    public void ACodeTypedAsTheScreenShowsItArrivesAsTwoArguments() => NodeSubCommand.CodeIn(["123", "456"]).ShouldBe("123456");

    [Theory]
    [InlineData("192.168.1.30")]
    [InlineData("1.2.3.4")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("::1")]
    [InlineData("abcdef")]
    public void AnythingElseIsNot(string typed) => NodeSubCommand.CodeIn([typed]).ShouldBeNull();

    [Fact]
    public void NothingTypedIsNoCode() => NodeSubCommand.CodeIn([]).ShouldBeNull();
}

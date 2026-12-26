using Console.Lib;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System;
using System.IO;
using TianWen.Cli;
using TianWen.Lib.Devices;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>What a verb prints is words (<see cref="TerminalWords"/>): a name in it that holds a control character is printed with a blank.</summary>
public class TerminalWordsTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("Kitchen laptop", "Kitchen laptop")]
    [InlineData("two lines,\nand a\ttab", "two lines,\nand a\ttab")]
    [InlineData("as Windows\r\nends them", "as Windows\r\nends them")]
    [InlineData("over the\rline", "over the line")]
    [InlineData("a\u001b[2Jb\u001b]0;t\u0007c\u009b1md\u007f", "a [2Jb ]0;t c 1md ")]
    public void AControlCharacterIsPrintedAsABlank(string text, string printed) => TerminalWords.Of(text).ShouldBe(printed);

    [Fact]
    public void EveryLineAVerbPrintsIsWords()
    {
        var (written, failed) = (new StringWriter(), new StringWriter());
        using var host = new ConsoleHost(new FakeExternal(output), Substitute.For<IHostApplicationLifetime>(), Substitute.For<IVirtualTerminal>(),
            SystemTimeProvider.Instance, NullLogger<ConsoleHost>.Instance, output: written, error: failed);

        host.WriteScrollable("a\u001b]0;t\u0007b");
        host.WriteScrollable("c\u001b[2J", newLine: false);
        host.WriteError("d\u001b[31m");

        written.ToString().ShouldBe($"a ]0;t b{Environment.NewLine}c [2J");
        failed.ToString().ShouldBe($"d [31m{Environment.NewLine}");
    }
}

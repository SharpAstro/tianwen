using Shouldly;
using TianWen.RemoteClient;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>The words of a node's answer (<see cref="NodeAnswer"/>), which go into the log, a note and the terminal: one line, of a length.</summary>
public class NodeAnswerTests
{
    [Theory]
    [InlineData("The mount is slewing", "The mount is slewing")]
    [InlineData("Zwölf Prüfungen, 望远镜", "Zwölf Prüfungen, 望远镜")]
    [InlineData("one\r\ntwo\tthree", "one  two three")]
    [InlineData("a\u001b]0;title\u0007b\u009b1m", "a ]0;title b 1m")]
    public void TheWordsOfAFailureAreOneLine(string text, string words) => NodeAnswer.Words(text).ShouldBe(words);

    [Fact]
    public void LongWordsEndInAnEllipsis()
    {
        NodeAnswer.Words(new string('a', NodeAnswer.MostWords)).Length.ShouldBe(NodeAnswer.MostWords);

        var cut = NodeAnswer.Words(new string('a', 100_000));

        cut.Length.ShouldBe(NodeAnswer.MostWords);
        cut.ShouldEndWith("a…");
    }

    [Fact]
    public void ACutLeavesNoHalfOfACharacter() => NodeAnswer.Cut("ab🙂cd", 4).ShouldBe("ab…");
}

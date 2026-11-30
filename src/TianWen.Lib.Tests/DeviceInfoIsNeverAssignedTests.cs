using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shouldly;
using TianWen.Lib.IO;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A source guard (#1598): <c>_deviceInfo</c> is a <c>ref</c> into the published cell, so <c>_deviceInfo = x</c> compiles and
/// writes the struct into the cell in place, which is the torn publication the cell exists to prevent. A driver publishes with
/// <c>PublishDeviceInfo</c> only.
/// </summary>
public class DeviceInfoIsNeverAssignedTests
{
    // An assignment, compound assignment or deconstruction target; not a comparison, a lambda or a member access.
    private static readonly Regex Assignment = new(
        @"(?<![\w.])_deviceInfo\s*([-+*/%&|^?]|<<|>>)?=(?![=>])|[(,]\s*_deviceInfo\s*[,)]\s*=(?![=>])",
        RegexOptions.None);

    private static readonly Regex CommentLine = new(@"^[ \t]*//[^\r\n]*", RegexOptions.Multiline);

    [Fact]
    [Trait("Category", "Invariant")]
    public void NoDriverAssignsDeviceInfoInPlace()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "TianWen.slnx")))
        {
            dir = dir.Parent;
        }
        if (dir is null)
        {
            return;
        }

        var lib = Path.Combine(dir.FullName, "src", "TianWen.Lib");
        var sep = Path.DirectorySeparatorChar;
        var offenders = FileEnumeration.EnumerateFiles(lib, ".cs", recursive: true)
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .SelectMany(f =>
            {
                // Comment lines (the doc that names the forbidden write) are blanked, so line numbers stay.
                var text = CommentLine.Replace(File.ReadAllText(f), string.Empty);
                return Assignment.Matches(text).Select(m => $"{Path.GetRelativePath(lib, f)}:{text.AsSpan(0, m.Index).Count('\n') + 1}");
            })
            .Order(StringComparer.Ordinal)
            .ToArray();

        offenders.ShouldBeEmpty("_deviceInfo written in place; publish a new cell with PublishDeviceInfo instead");
    }

    [Theory]
    [InlineData("_deviceInfo = x;", true)]
    [InlineData("    _deviceInfo=default;", true)]
    [InlineData("(a, _deviceInfo) = t;", true)]
    [InlineData("if (_deviceInfo == x) { }", false)]
    [InlineData("var v = _deviceInfo.Close();", false)]
    [InlineData("ref var i = ref _deviceInfo;", false)]
    public void TheGuardSeesAnAssignmentAndNothingElse(string source, bool matches)
        => Assignment.IsMatch(source).ShouldBe(matches);
}

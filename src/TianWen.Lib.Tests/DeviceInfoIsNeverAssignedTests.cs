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
    // An assignment, compound assignment (including ??=, <<= and >>=) or deconstruction target, spelled bare or as
    // this._deviceInfo; a field written through the ref (_deviceInfo.Field = x); or _deviceInfo handed on as out or ref
    // to a callee that may write it. Not a comparison, a lambda or a plain read.
    private static readonly Regex Assignment = new(
        @"(?<![\w.])(this\s*\.\s*)?_deviceInfo\s*([-+*/%&|^]|\?\?|<<|>>|>>>)?=(?![=>])"
        + @"|[(,]\s*(this\s*\.\s*)?_deviceInfo\s*[,)]\s*=(?![=>])"
        + @"|(?<![\w.])(this\s*\.\s*)?_deviceInfo\s*\.\s*\w+\s*([-+*/%&|^]|\?\?|<<|>>|>>>)?=(?![=>])"
        + @"|\bout\s+(this\s*\.\s*)?_deviceInfo\b(?!\s*\.)",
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

        var src = Path.Combine(dir.FullName, "src");
        var sep = Path.DirectorySeparatorChar;
        // The vendor drivers (TianWen.Devices.Native) derive from the same base, so they are guarded too.
        var offenders = new[] { "TianWen.Lib", "TianWen.Devices.Native" }
            .Select(p => Path.Combine(src, p))
            .Where(Directory.Exists)
            .SelectMany(root => FileEnumeration.EnumerateFiles(root, ".cs", recursive: true))
            .Where(f => !f.Contains($"{sep}bin{sep}", StringComparison.Ordinal) && !f.Contains($"{sep}obj{sep}", StringComparison.Ordinal))
            .SelectMany(f =>
            {
                // Comment lines (the doc that names the forbidden write) are blanked, so line numbers stay.
                var text = CommentLine.Replace(File.ReadAllText(f), string.Empty);
                return Assignment.Matches(text).Select(m => $"{Path.GetRelativePath(src, f)}:{text.AsSpan(0, m.Index).Count('\n') + 1}");
            })
            .Order(StringComparer.Ordinal)
            .ToArray();

        offenders.ShouldBeEmpty("_deviceInfo written in place; publish a new cell with PublishDeviceInfo instead");
    }

    [Theory]
    [InlineData("_deviceInfo = x;", true)]
    [InlineData("    _deviceInfo=default;", true)]
    [InlineData("(a, _deviceInfo) = t;", true)]
    [InlineData("_deviceInfo ??= x;", true)]
    [InlineData("this._deviceInfo = x;", true)]
    [InlineData("_deviceInfo.Open = 3;", true)]
    [InlineData("Foo(out _deviceInfo);", true)]
    [InlineData("if (_deviceInfo.Open == 3) { }", false)]
    [InlineData("if (_deviceInfo == x) { }", false)]
    [InlineData("var v = _deviceInfo.Close();", false)]
    [InlineData("ref var i = ref _deviceInfo;", false)]
    public void TheGuardSeesAnAssignmentAndNothingElse(string source, bool matches)
        => Assignment.IsMatch(source).ShouldBe(matches);
}

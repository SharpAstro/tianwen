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
    // The target is _deviceInfo, bare or as this._deviceInfo, optionally followed by a field path (_deviceInfo.A.B), which
    // writes through the ref into the cell. Flagged: an assignment or compound assignment (including ??=, <<= and >>=);
    // a deconstruction target in any position of the tuple; ++ or -- on it; and it handed on as out anywhere, or as a
    // ref argument after ( or ,. Not a comparison, a lambda, a plain read, or a ref local or ref return
    // (= ref _deviceInfo). Known limit: a tuple element that holds parentheses or an = is followed only when
    // _deviceInfo is the last element, so (_deviceInfo, M(x)) = t; is missed.
    private const string Target = @"(this\s*\.\s*)?_deviceInfo\b(\s*\.\s*\w+)*";

    private static readonly Regex Assignment = new(
        @"(?<![\w.])" + Target + @"\s*([-+*/%&|^]|\?\?|<<|>>|>>>)?=(?![=>])"
        + @"|\((?:[^()=;]*,)?\s*" + Target + @"\s*(?:,[^()=;]*)?\)\s*=(?![=>])"
        + @"|,\s*" + Target + @"\s*\)\s*=(?![=>])"
        + @"|(?<![\w.])" + Target + @"\s*(\+\+|--)"
        + @"|(\+\+|--)\s*" + Target
        + @"|\bout\s+" + Target
        + @"|[(,]\s*ref\s+" + Target,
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
    [InlineData("_deviceInfo.A.B = 3;", true)]
    [InlineData("_deviceInfo.Open++;", true)]
    [InlineData("--_deviceInfo.Open;", true)]
    [InlineData("(a, _deviceInfo.Open) = t;", true)]
    [InlineData("Foo(ref _deviceInfo);", true)]
    [InlineData("Foo(x, ref this._deviceInfo.Open);", true)]
    [InlineData("Foo(out _deviceInfo.Open);", true)]
    [InlineData("(_deviceInfo, a) = t;", true)]
    [InlineData("(a, _deviceInfo, b) = t;", true)]
    [InlineData("(_deviceInfo.Open, a) = t;", true)]
    [InlineData("(a, _deviceInfo.Open, b) = t;", true)]
    [InlineData("((a, b), _deviceInfo) = t;", true)]
    [InlineData("(M(x), _deviceInfo) = t;", true)]
    [InlineData("(a[i == 1 ? 0 : 1], _deviceInfo) = t;", true)]
    [InlineData("(_deviceInfo, M(x)) = t;", false)] // known limit: an element with parentheses after the target
    [InlineData("if ((a, _deviceInfo) == t) { }", false)]
    [InlineData("Foo(a, _deviceInfo) => x;", false)]
    [InlineData("return ref _deviceInfo;", false)]
    [InlineData("Volatile.Read(ref _deviceInfoCell);", false)]
    [InlineData("Volatile.Write(ref _deviceInfoCell, x);", false)]
    [InlineData("if (_deviceInfo.Open == 3) { }", false)]
    [InlineData("if (_deviceInfo == x) { }", false)]
    [InlineData("var v = _deviceInfo.Close();", false)]
    [InlineData("ref var i = ref _deviceInfo;", false)]
    public void TheGuardSeesAnAssignmentAndNothingElse(string source, bool matches)
        => Assignment.IsMatch(source).ShouldBe(matches);
}
